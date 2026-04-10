using FrogBets.Domain.Entities;
using FrogBets.Domain.Enums;
using FrogBets.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace FrogBets.Api.Services;

public class BetService : IBetService
{
    private readonly FrogBetsDbContext _db;
    private readonly IBalanceService _balanceService;

    public BetService(FrogBetsDbContext db, IBalanceService balanceService)
    {
        _db = db;
        _balanceService = balanceService;
    }

    /// <inheritdoc/>
    public async Task<Guid> CreateBetAsync(Guid creatorId, Guid marketId, string creatorOption, decimal amount)
    {
        if (amount <= 0)
            throw new InvalidOperationException("AMOUNT_NOT_POSITIVE");

        // Use a Serializable transaction to prevent TOCTOU race on duplicate-bet check + balance reservation
        await using var tx = await _db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable);

        try
        {
            // Load market with its game
            var market = await _db.Markets
                .Include(m => m.Game)
                .FirstOrDefaultAsync(m => m.Id == marketId)
                ?? throw new KeyNotFoundException($"Market {marketId} not found.");

            // Validate market is open
            if (market.Status != MarketStatus.Open)
                throw new InvalidOperationException("MARKET_NOT_OPEN");

            // Validate game is still scheduled (not started)
            if (market.Game.Status != GameStatus.Scheduled)
                throw new InvalidOperationException("GAME_ALREADY_STARTED");

            // Validate creator option based on market type
            await ValidateOptionAsync(market.Type, creatorOption);

            // Validate no duplicate bet by same user on same market
            var hasDuplicate = await _db.Bets.AnyAsync(b =>
                b.MarketId == marketId &&
                b.CreatorId == creatorId &&
                (b.Status == BetStatus.Pending || b.Status == BetStatus.Active));

            if (hasDuplicate)
                throw new InvalidOperationException("DUPLICATE_BET_ON_MARKET");

            // Load user and reserve balance inline (avoiding nested transaction)
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == creatorId)
                ?? throw new KeyNotFoundException($"User {creatorId} not found.");

            if (user.VirtualBalance < amount)
                throw new InvalidOperationException("INSUFFICIENT_BALANCE");

            user.VirtualBalance -= amount;
            user.ReservedBalance += amount;

            // Create the bet
            var bet = new Bet
            {
                Id            = Guid.NewGuid(),
                MarketId      = marketId,
                CreatorId     = creatorId,
                CreatorOption = creatorOption,
                Amount        = amount,
                Status        = BetStatus.Pending,
                CreatedAt     = DateTime.UtcNow,
            };

            _db.Bets.Add(bet);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();

            return bet.Id;
        }
        catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("IX_Bets_MarketId_CreatorId_Unique") == true)
        {
            // Unique constraint violation — concurrent bet slipped through
            throw new InvalidOperationException("DUPLICATE_BET_ON_MARKET");
        }
    }

    /// <inheritdoc/>
    public async Task CoverBetAsync(Guid coverId, Guid betId)
    {
        // Use a Serializable transaction to guarantee exclusive coverage (SELECT FOR UPDATE semantics)
        await using var tx = await _db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable);

        // Load bet with its market (needed for opposite-option logic)
        var bet = await _db.Bets
            .Include(b => b.Market)
            .FirstOrDefaultAsync(b => b.Id == betId)
            ?? throw new KeyNotFoundException($"Bet {betId} not found.");

        // Reject self-coverage
        if (bet.CreatorId == coverId)
            throw new InvalidOperationException("CANNOT_COVER_OWN_BET");

        // Reject if bet is not pending
        if (bet.Status != BetStatus.Pending)
            throw new InvalidOperationException("BET_NOT_AVAILABLE");

        // Determine the opposite option for the coverer
        var covererOption = GetOppositeOption(bet.Market.Type, bet.CreatorOption);

        // Reserve coverer's balance inline (avoiding nested transaction)
        var coverer = await _db.Users.FirstOrDefaultAsync(u => u.Id == coverId)
            ?? throw new KeyNotFoundException($"User {coverId} not found.");

        if (coverer.VirtualBalance < bet.Amount)
            throw new InvalidOperationException("INSUFFICIENT_BALANCE");

        coverer.VirtualBalance -= bet.Amount;
        coverer.ReservedBalance += bet.Amount;

        // Update bet to Active
        bet.CoveredById  = coverId;
        bet.CovererOption = covererOption;
        bet.Status       = BetStatus.Active;
        bet.CoveredAt    = DateTime.UtcNow;

        // Create notification for the bet creator
        _db.Notifications.Add(new Notification
        {
            Id        = Guid.NewGuid(),
            UserId    = bet.CreatorId,
            Message   = "Sua aposta foi coberta!",
            IsRead    = false,
            CreatedAt = DateTime.UtcNow,
        });

        await _db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <inheritdoc/>
    public async Task CancelBetAsync(Guid requesterId, Guid betId)
    {
        // Use a Serializable transaction to guard against concurrent cancel + cover race
        await using var tx = await _db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable);

        var bet = await _db.Bets.FindAsync(betId)
            ?? throw new KeyNotFoundException($"Bet {betId} not found.");

        // Only the creator can cancel
        if (bet.CreatorId != requesterId)
            throw new InvalidOperationException("NOT_BET_OWNER");

        // Only pending bets can be cancelled
        if (bet.Status != BetStatus.Pending)
            throw new InvalidOperationException("CANNOT_CANCEL_ACTIVE_BET");

        // Release reserved balance back to the creator inline (avoiding nested transaction)
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == requesterId)
            ?? throw new KeyNotFoundException($"User {requesterId} not found.");

        user.ReservedBalance -= bet.Amount;
        user.VirtualBalance += bet.Amount;

        bet.Status = BetStatus.Cancelled;
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private async Task ValidateOptionAsync(MarketType marketType, string option)
    {
        if (string.IsNullOrWhiteSpace(option))
            throw new InvalidOperationException("INVALID_BET_OPTION");

        if (marketType is MarketType.MapWinner or MarketType.SeriesWinner)
        {
            if (option != "TeamA" && option != "TeamB")
                throw new InvalidOperationException("INVALID_BET_OPTION");
        }
        else
        {
            // For player-based markets, validate against known player nicknames.
            // Strip NOT_ prefix so users can bet against a player (e.g. NOT_player1).
            var nickname = option.StartsWith("NOT_") ? option[4..] : option;
            var playerExists = await _db.CS2Players.AnyAsync(p => p.Nickname == nickname);
            if (!playerExists)
                throw new InvalidOperationException("INVALID_BET_OPTION");
        }
    }

    private static string GetOppositeOption(MarketType marketType, string creatorOption)
    {
        if (marketType is MarketType.MapWinner or MarketType.SeriesWinner)
        {
            return creatorOption == "TeamA" ? "TeamB" : "TeamA";
        }
        // For player-based markets, prefix with NOT_
        return creatorOption.StartsWith("NOT_")
            ? creatorOption[4..]
            : "NOT_" + creatorOption;
    }

    /// <inheritdoc/>
    public async Task<List<BetDto>> GetUserBetsAsync(Guid userId)
    {
        var bets = await _db.Bets
            .Include(b => b.Market)
            .Where(b => b.CreatorId == userId || b.CoveredById == userId)
            .ToListAsync();

        // Settled bets ordered by SettledAt descending; others by CreatedAt descending
        return bets
            .OrderByDescending(b => b.Status == BetStatus.Settled ? 1 : 0)
            .ThenByDescending(b => b.SettledAt ?? DateTime.MinValue)
            .ThenByDescending(b => b.CreatedAt)
            .Select(ToDto)
            .ToList();
    }

    /// <inheritdoc/>
    public async Task<List<BetDto>> GetMarketplaceBetsAsync(Guid excludeUserId)
    {
        var bets = await _db.Bets
            .Include(b => b.Market)
            .Where(b => b.Status == BetStatus.Pending && b.CreatorId != excludeUserId)
            .OrderByDescending(b => b.CreatedAt)
            .ToListAsync();

        return bets.Select(ToDto).ToList();
    }

    private static BetDto ToDto(Bet b) => new(
        b.Id,
        b.MarketId,
        b.Market.Type,
        b.Market.MapNumber,
        b.Market.GameId,
        b.CreatorOption,
        b.CovererOption,
        b.Amount,
        b.Status,
        b.Result,
        b.CoveredById,
        b.CreatedAt,
        b.CoveredAt,
        b.SettledAt
    );
}
