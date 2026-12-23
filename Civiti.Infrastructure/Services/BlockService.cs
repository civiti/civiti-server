using Civiti.Infrastructure.Data;
using Civiti.Domain.Constants;
using Civiti.Domain.Exceptions;
using Civiti.Domain.Entities;
using Civiti.Application.Responses.User;
using Civiti.Application.Services;
using Microsoft.EntityFrameworkCore;

namespace Civiti.Infrastructure.Services;

public class BlockService(
    ILogger<BlockService> logger,
    CivitiDbContext context) : IBlockService
{
    public async Task<(bool Success, BlockUserResponse? Data, string? Error)> BlockUserAsync(
        Guid targetUserId,
        string supabaseUserId)
    {
        try
        {
            UserProfile? user = await context.UserProfiles
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(u => u.SupabaseUserId == supabaseUserId);

            if (user == null)
                return (false, null, DomainErrors.UserNotFound);
            if (user.IsDeleted)
                throw new AccountDeletedException();

            // Everything below works on the resolved profile id: the content filters compare
            // BlockedUserId with the author's internal id, so storing the id as received could
            // create a block that hides nothing, or let users block themselves.
            Guid? targetProfileId = await FindProfileIdAsync(context.UserProfiles, targetUserId);

            if (targetProfileId is not { } blockedUserId)
                return (false, null, DomainErrors.TargetUserNotFound);

            if (user.Id == blockedUserId)
                return (false, null, DomainErrors.CannotBlockSelf);

            // Check if already blocked
            var alreadyBlocked = await context.BlockedUsers
                .AnyAsync(b => b.UserId == user.Id && b.BlockedUserId == blockedUserId);

            if (alreadyBlocked)
                return (false, null, DomainErrors.AlreadyBlocked);

            var now = DateTime.UtcNow;
            BlockedUser blocked = new()
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                BlockedUserId = blockedUserId,
                CreatedAt = now
            };

            context.BlockedUsers.Add(blocked);
            await context.SaveChangesAsync();

            logger.LogInformation(
                "User {UserId} blocked user {BlockedUserId}",
                user.Id, blockedUserId);

            return (true, new BlockUserResponse
            {
                BlockedUserId = blockedUserId,
                BlockedAt = now
            }, null);
        }
        catch (AccountDeletedException)
        {
            throw;
        }
        catch (DbUpdateException ex) when (
            ex.InnerException?.Message.Contains("23505") == true)
        {
            // Unique constraint violation from concurrent duplicate block request
            return (false, null, DomainErrors.AlreadyBlocked);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error blocking user: {TargetUserId}", targetUserId);
            throw;
        }
    }

    public async Task<(bool Success, string? Error)> UnblockUserAsync(
        Guid targetUserId,
        string supabaseUserId)
    {
        try
        {
            UserProfile? user = await context.UserProfiles
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(u => u.SupabaseUserId == supabaseUserId);

            if (user == null)
                return (false, DomainErrors.UserNotFound);
            if (user.IsDeleted)
                throw new AccountDeletedException();

            // Deleted accounts stay on the block list, so they have to be found here too.
            Guid blockedUserId =
                await FindProfileIdAsync(context.UserProfiles.IgnoreQueryFilters(), targetUserId) ?? targetUserId;

            var rowsDeleted = await context.BlockedUsers
                .Where(b => b.UserId == user.Id && b.BlockedUserId == blockedUserId)
                .ExecuteDeleteAsync();

            if (rowsDeleted == 0)
                return (false, DomainErrors.UserNotBlocked);

            logger.LogInformation(
                "User {UserId} unblocked user {BlockedUserId}",
                user.Id, blockedUserId);

            return (true, null);
        }
        catch (AccountDeletedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error unblocking user: {TargetUserId}", targetUserId);
            throw;
        }
    }

    public async Task<(bool Success, List<BlockedUserResponse>? Data, string? Error)> GetBlockedUsersAsync(
        string supabaseUserId)
    {
        try
        {
            UserProfile? user = await context.UserProfiles
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(u => u.SupabaseUserId == supabaseUserId);

            if (user == null)
                return (false, null, DomainErrors.UserNotFound);
            if (user.IsDeleted)
                throw new AccountDeletedException();

            List<BlockedUserResponse> blockedUsers = await context.BlockedUsers
                .IgnoreQueryFilters()
                .Where(b => b.UserId == user.Id)
                .OrderByDescending(b => b.CreatedAt)
                .Take(500)
                .Select(b => new BlockedUserResponse
                {
                    UserId = b.BlockedUserId,
                    DisplayName = b.Blocked == null || b.Blocked.IsDeleted ? "Deleted User" : b.Blocked.DisplayName,
                    PhotoUrl = b.Blocked == null || b.Blocked.IsDeleted ? null : b.Blocked.PhotoUrl,
                    BlockedAt = b.CreatedAt
                })
                .ToListAsync();

            return (true, blockedUsers, null);
        }
        catch (AccountDeletedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting blocked users for: {SupabaseUserId}", supabaseUserId);
            throw;
        }
    }

    /// <summary>
    /// Finds a profile by either of the two ids clients hold: the Supabase auth id, which is what
    /// issues and comments expose as <c>user.id</c>, or the internal id, which is what the blocked
    /// users list and the leaderboard return. An internal match wins, so the result is stable.
    /// </summary>
    private static async Task<Guid?> FindProfileIdAsync(IQueryable<UserProfile> profiles, Guid id)
    {
        var supabaseUserId = id.ToString();

        return await profiles
            .Where(u => u.Id == id || u.SupabaseUserId == supabaseUserId)
            .OrderByDescending(u => u.Id == id)
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync();
    }
}
