using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Data;
using SentenceStudio.Shared.Models;
using Shiny.DocumentDb;

namespace SentenceStudio.Services;

/// <summary>
/// Saves and resumes in-progress activity runs. The original shared one run id across clients so sync merged them
/// (<see cref="SyncIds.ActivitySession"/>) and copied a finished run's record aside before reviving it; with one local
/// store a finished run simply keeps its row and the next run gets a row of its own.
/// </summary>
[Singleton(AsSelf = true)]
public class ActivitySessionService(IDocumentStore store, ILogger<ActivitySessionService> logger) : IActivitySessionService
{
    public async Task<ActivitySession?> GetResumableAsync(string userId, string activityType, string launchContextKey)
    {
        if (string.IsNullOrEmpty(userId))
        {
            logger.LogWarning("GetResumableAsync called with no userId for activity {ActivityType}; returning null to prevent cross-tenant data leak.", activityType);
            return null;
        }

        var sessions = await this.InProgressAsync(userId, activityType, launchContextKey);
        return sessions.FirstOrDefault();
    }

    public async Task<ActivitySession?> SaveSnapshotAsync(string userId, string activityType, string launchContextKey, string stateJson)
    {
        if (string.IsNullOrEmpty(userId))
        {
            logger.LogWarning("SaveSnapshotAsync called with no userId for activity {ActivityType}; snapshot was not saved to prevent cross-tenant data leak.", activityType);
            return null;
        }

        var now = DateTime.UtcNow;
        var inProgress = await this.InProgressAsync(userId, activityType, launchContextKey);
        var current = inProgress.FirstOrDefault();

        await using var session = store.OpenSession();

        // any older in-progress duplicate is marked abandoned, never deleted
        foreach (var older in inProgress.Skip(1))
        {
            older.Status = ActivitySessionStatus.Abandoned;
            older.UpdatedAt = now;
            session.Update(older);
        }

        if (current is not null)
        {
            current.StateJson = stateJson;
            current.UpdatedAt = now;
            current.CompletedAt = null;
            session.Update(current);
        }
        else
        {
            var runId = SyncIds.ActivitySession(userId, activityType, launchContextKey);
            var runIdTaken = await store.Exists<ActivitySession>(runId);
            current = new ActivitySession
            {
                Id = runIdTaken ? Guid.NewGuid().ToString() : runId,
                UserId = userId,
                ActivityType = activityType,
                LaunchContextKey = launchContextKey,
                StateJson = stateJson,
                Status = ActivitySessionStatus.InProgress,
                StartedAt = now,
                UpdatedAt = now
            };
            session.Add(current);
        }

        await session.SaveChanges();
        return current;
    }

    public async Task CompleteAsync(string userId, string activityType, string launchContextKey)
    {
        if (string.IsNullOrEmpty(userId))
        {
            logger.LogWarning("CompleteAsync called with no userId for activity {ActivityType}; no activity sessions were completed.", activityType);
            return;
        }

        var sessions = await this.InProgressAsync(userId, activityType, launchContextKey);
        if (sessions.Count == 0)
        {
            logger.LogWarning("CompleteAsync found no in-progress activity session for user {UserId}, activity {ActivityType}, context {LaunchContextKey}.", userId, activityType, launchContextKey);
            return;
        }

        var now = DateTime.UtcNow;
        await using var session = store.OpenSession();
        foreach (var run in sessions)
        {
            run.Status = ActivitySessionStatus.Completed;
            run.CompletedAt = now;
            run.UpdatedAt = now;
            session.Update(run);
        }
        await session.SaveChanges();
    }

    public async Task AbandonAsync(string userId, string sessionId)
    {
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(sessionId))
        {
            logger.LogWarning("AbandonAsync called with no userId or session for activity session {SessionId}; no activity sessions were abandoned.", sessionId);
            return;
        }

        var run = await store.Get<ActivitySession>(sessionId);
        if (run is null || run.UserId != userId)
        {
            logger.LogWarning("AbandonAsync called for missing activity session {SessionId} scoped to user {UserId}.", sessionId, userId);
            return;
        }

        run.Status = ActivitySessionStatus.Abandoned;
        run.UpdatedAt = DateTime.UtcNow;
        await store.Update(run);
    }

    /// <summary>The in-progress runs, newest first (by UpdatedAt, then StartedAt, then Id).</summary>
    async Task<List<ActivitySession>> InProgressAsync(string userId, string activityType, string launchContextKey)
    {
        var sessions = await store.Query<ActivitySession>()
            .Where(s => s.UserId == userId
                && s.ActivityType == activityType
                && s.LaunchContextKey == launchContextKey
                && s.Status == ActivitySessionStatus.InProgress)
            .ToListAsync();

        return sessions
            .OrderByDescending(s => s.UpdatedAt)
            .ThenByDescending(s => s.StartedAt)
            .ThenByDescending(s => s.Id, StringComparer.Ordinal)
            .ToList();
    }
}
