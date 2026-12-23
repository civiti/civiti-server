using System.Diagnostics;
using Anthropic.SDK;
using Anthropic.SDK.Messaging;
using Civiti.Application.Requests.Issues;
using Civiti.Application.Responses.Issues;
using Civiti.Application.Services;
using Civiti.Infrastructure.Configuration;

namespace Civiti.Infrastructure.Services.Claude;

/// <summary>
/// <see cref="IPhotoDraftService"/> with one Claude request per draft and no retry: the user is
/// waiting, and writing by hand is always possible.
/// <para>
/// The photos, the note and the draft can hold personal data, so none of them is ever logged. That
/// includes exception messages, because a provider error can quote the request.
/// </para>
/// </summary>
public sealed class ClaudePhotoDraftService(
    ILogger<ClaudePhotoDraftService> logger,
    ClaudeConfiguration configuration,
    PhotoDraftRateLimiter rateLimiter,
    IPhotoDraftUsageStore usageStore,
    AnthropicClient anthropicClient)
    : IPhotoDraftService
{
    private const string UnavailableWarning = "Completarea automată nu este disponibilă acum. Poți scrie tu sesizarea.";
    private const string TimeoutWarning = "Completarea automată a durat prea mult. Poți scrie tu sesizarea.";
    private const string NoDraftWarning = "Nu am putut completa automat sesizarea. Scrie tu câteva cuvinte.";

    /// <inheritdoc />
    public PhotoDraftResult? CheckBeforeReading(Guid userProfileId)
    {
        // First, because the limiter cannot be built with a limit of 0.
        if (!configuration.ArePhotoDraftsEnabled)
        {
            logger.LogWarning("Photo drafts are not configured or are switched off");
            return Fallback(UnavailableWarning);
        }

        if (!rateLimiter.TryAcquire(userProfileId))
        {
            logger.LogWarning("User {UserId} reached the photo draft limit per minute", userProfileId);
            return PhotoDraftResult.Limited(PhotoDraftLimit.PerMinute);
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<PhotoDraftResult> CreateDraftAsync(
        DraftFromPhotosRequest request, Guid userProfileId, CancellationToken cancellationToken = default)
    {
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(configuration.PhotoDraftTimeoutSeconds));

            // Counted just before the call and never given back, because a call that fails or is
            // abandoned can still be billed.
            switch (await TryCountAsync(userProfileId, timeout.Token))
            {
                case null:
                    return Fallback(UnavailableWarning);
                case false:
                    logger.LogWarning("User {UserId} reached the daily photo draft limit", userProfileId);
                    return PhotoDraftResult.Limited(PhotoDraftLimit.PerDay);
            }

            MessageResponse? response = await anthropicClient.Messages.GetClaudeMessageAsync(
                PhotoDraftPrompt.BuildRequest(request, configuration), timeout.Token);

            var photoCount = request.Photos?.Count ?? 0;
            logger.LogInformation(
                "Photo draft answered in {DurationMs} ms: {PhotoCount} photos, {InputTokens} input tokens, {OutputTokens} output tokens, stop_reason {StopReason}",
                ElapsedMs(startedAt), photoCount, response?.Usage?.InputTokens, response?.Usage?.OutputTokens, response?.StopReason);

            var text = ClaudeEnhancementService.ReadCompletedText(logger, response, "photo draft", lastBlockOnly: true);
            if (text is null)
            {
                return Fallback(NoDraftWarning);
            }

            PhotoDraftResponse? draft = PhotoDraftParser.Parse(text, photoCount, out List<string> droppedFields);
            if (draft is null)
            {
                logger.LogWarning("Photo draft was not in the expected format; discarding it");
                return Fallback(NoDraftWarning);
            }

            if (droppedFields.Count > 0)
            {
                logger.LogWarning("Photo draft fields broke an output rule and were left empty: {Fields}", droppedFields);
            }

            return PhotoDraftResult.From(draft);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Photo draft abandoned by the client after {DurationMs} ms", ElapsedMs(startedAt));
            return Fallback(NoDraftWarning);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Photo draft timed out after {DurationMs} ms", ElapsedMs(startedAt));
            return Fallback(TimeoutWarning);
        }
        catch (Exception ex)
        {
            logger.LogError(
                "Photo draft failed after {DurationMs} ms: {ExceptionType}, provider status {StatusCode}",
                ElapsedMs(startedAt), ex.GetType().Name, (int?)(ex as HttpRequestException)?.StatusCode);
            return Fallback(NoDraftWarning);
        }
    }

    /// <summary>
    /// Null when the counter could not be read. No draft is made then: the daily limit is what keeps
    /// the cost under control, and without a draft the user can still write the report.
    /// </summary>
    private async Task<bool?> TryCountAsync(Guid userProfileId, CancellationToken cancellationToken)
    {
        try
        {
            return await usageStore.TryCountAsync(userProfileId, configuration.PhotoDraftDailyLimit, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An error and not a warning: a missing table would switch drafts off for everybody.
            logger.LogError(ex, "Could not count the photo draft of user {UserId}; answering without a draft", userProfileId);
            return null;
        }
    }

    private static long ElapsedMs(long startedAt) => (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

    private static PhotoDraftResult Fallback(string warning) =>
        PhotoDraftResult.From(new PhotoDraftResponse { UsedFallback = true, Warning = warning });
}
