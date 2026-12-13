using FiMAdminApi.Clients;
using FiMAdminApi.Clients.Extensions;
using FiMAdminApi.Clients.Models;
using FiMAdminApi.Data.EfPgsql;
using FiMAdminApi.Models.Enums;
using FiMAdminApi.Models.Models;
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Event = FiMAdminApi.Models.Models.Event;

namespace FiMAdminApi.Services;

public class EventStreamService(DataContext dataContext, IServiceProvider services, ILogger<EventStreamService> logger)
{
    /// <summary>
    /// Pull any livestreams from the datasource into the DB, will not
    /// overwrite existing streams.
    ///
    /// NOTE: Does not save changes to the DB context, do that on your own.
    /// </summary>
    public async Task SyncEventStreamsFromDataSource(Event evt, Clients.Models.Event? clientEvent = null)
    {
        if (evt.SyncSource is null || evt.Season is null || string.IsNullOrEmpty(evt.Code))
            throw new ApplicationException("Unable to sync streams without a sync source");

        if (clientEvent is null)
        {
            var dataClient = services.GetRequiredKeyedService<IDataClient>(evt.SyncSource);
            clientEvent = await dataClient.GetEventAsync(evt.Season!, evt.Code);

            if (clientEvent is null) throw new ApplicationException($"Unable to get event {evt.Code} from data source");
        }
        
        if (clientEvent.Webcasts is null || clientEvent.Webcasts.Length == 0) return;

        var dbStreams = await dataContext.EventStreams.Where(s => s.EventId == evt.Id).ToListAsync();

        var streamsToAdd = clientEvent.Webcasts.Where(w => !dbStreams.Any(d =>
            d.Platform == w.Platform && d.InternalId == w.InternalId && d.Channel == w.Channel)).ToList();

        if (streamsToAdd.Count == 0) return;
        
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(evt.TimeZone, out var timeZone))
            timeZone = TimeZoneInfo.Utc;

        foreach (var stream in streamsToAdd)
        {
            var startTime = evt.StartTime;
            var endTime = evt.EndTime;

            if (stream.Date is not null)
            {
                var dateTime = stream.Date.Value.ToDateTime(TimeOnly.MinValue);
                startTime = new DateTimeOffset(dateTime, timeZone.GetUtcOffset(dateTime)).UtcDateTime;
                endTime = startTime.AddDays(1).AddSeconds(-1);
            }

            dataContext.EventStreams.Add(new EventStream
            {
                EventId = evt.Id,
                Title = $"{evt.StartTime.Year} {evt.Name}{(startTime != evt.StartTime ? $" - {startTime.DayOfWeek.ToString()}" : "")}",
                Primary = true,
                Platform = stream.Platform,
                Channel = stream.Channel,
                Url = stream.Url,
                InternalId = stream.InternalId,
                StartTime = startTime,
                EndTime = endTime
            });
        }
    }
    
    /// <param name="defaultYoutubeStreams">
    /// Per-batch cache of each YouTube account's resolved default stream key, so every broadcast in a batch binds to the
    /// same key (and at most one key is ever created if the account has none). Pass null to resolve for this event only.
    /// </param>
    public async Task CreateEventStreamFromRoute(Event evt, CancellationToken? cancellationToken = null,
        ConcurrentDictionary<string, Lazy<Task<ResolvedYoutubeStream?>>>? defaultYoutubeStreams = null)
    {
        var ct = cancellationToken ?? CancellationToken.None;
        
        if (evt.TruckRoute == null)
        {
            logger.LogWarning("Event {EventId} has no associated truck route; skipping stream creation", evt.Id);
            return;
        }

        // skip if no streaming config
        var routeStreamConfig = evt.TruckRoute.StreamingConfig;
        if (routeStreamConfig?.Channel_Type == null)
        {
            logger.LogWarning(
                "Truck route {TruckRouteId} has no streaming config for event {EventId}; skipping stream creation",
                evt.TruckRoute.Id, evt.Id);
            return;
        }

        // skip if no streaming channel id or type
        if (string.IsNullOrWhiteSpace(routeStreamConfig.Channel_Id))
        {
            logger.LogWarning(
                "Truck route {TruckRouteId} has incomplete streaming config for event {EventId}; skipping stream creation",
                evt.TruckRoute.Id, evt.Id);
            return;
        }

        // create the stream based on provider
        var streamKey = string.Empty;
        var rtmpUrl = string.Empty;
        var streams = new List<StreamInfo>();
        var provider = routeStreamConfig.Channel_Type.Value;

        var description = evt.GetWebUrl(WebUrlType.Home);
        var descriptionShort = $" {evt.GetWebUrl(WebUrlType.ShortLink)}";
        var prefix = "";
        var program = "";
        switch (evt.SyncSource)
        {
            case DataSources.FtcEvents:
                prefix = $"{evt.StartTime:yyyy} MI FTC";
                program = "FTC";
                break;
            case DataSources.FrcEvents:
            case DataSources.BlueAlliance:
                prefix = $"{evt.StartTime:yyyy} MI FRC";
                program = "FRC";
                break;
        }

        // Actually create or update the stream
        if (provider == StreamPlatform.Twitch)
        {
            logger.LogInformation("Creating Twitch event stream for event {EventId}", evt.Id);
            var twitchService = services.GetService<TwitchService>();
            if (twitchService != null)
            {
                var twitchSuccess = await twitchService.UpdateLivestreamInformation(routeStreamConfig.Channel_Id!,
                    $"{prefix} {evt.Name}{descriptionShort}");
                if (twitchSuccess)
                {
                    streamKey = await twitchService.GetStreamKey(routeStreamConfig.Channel_Id!);
                    var config = services.GetService<IConfiguration>();
                    if (config != null)
                    {
                        var configuredRtmp = config["Twitch:RtmpUrl"];
                        if (!string.IsNullOrWhiteSpace(configuredRtmp))
                        {
                            rtmpUrl = configuredRtmp;
                        }
                        else
                        {
                            logger.LogWarning(
                                "Twitch:RtmpUrl not set in configuration; falling back to default RTMP URL for channel {ChannelId}",
                                routeStreamConfig.Channel_Id);
                            rtmpUrl = "rtmp://use20.contribute.live-video.net/app/";
                        }
                    }
                    else
                    {
                        logger.LogWarning(
                            "IConfiguration service unavailable; falling back to default RTMP URL for channel {ChannelId}",
                            routeStreamConfig.Channel_Id);
                        rtmpUrl = "rtmp://use20.contribute.live-video.net/app/";
                    }
                    streams.Add(new StreamInfo
                    {
                        EmbedUrl = $"https://player.twitch.tv/?channel={routeStreamConfig.Channel_Id}",
                        ChannelUrl = $"https://www.twitch.tv/{routeStreamConfig.Channel_Id}",
                        StreamName = $"{prefix} {evt.Name}",
                        StartTime = evt.StartTime,
                        EndTime = evt.EndTime,
                        InternalId = routeStreamConfig.Channel_Id,
                        IsUpdate = false
                    });
                }
            }
        }
        else if (provider == StreamPlatform.Youtube)
        {
            logger.LogInformation("Creating YouTube event stream for event {EventId}", evt.Id);
            var youtubeService = services.GetService<YoutubeService>();
            var thumbnailService = services.GetService<ThumbnailService>();

            // Get all livestreams that exist for the current event
            var existingStreams = await dataContext.EventStreams
                .Where(es => es.EventId == evt.Id && es.Platform == StreamPlatform.Youtube)
                .ToListAsync(ct);
            if (youtubeService != null && thumbnailService != null)
            {
                logger.LogInformation(
                    "YouTubeService and ThumbnailService available; proceeding to create YouTube stream for event {EventId}",
                    evt.Id);
                try
                {
                    // Count number of days that the event is going on
                    var eventDuration = Math.Ceiling((evt.EndTime - evt.StartTime).TotalDays) - 2; // -1 day for "buffer" day, -1 because math is hard.
                    var acctId = routeStreamConfig.Channel_Id!;

                    logger.LogInformation("YouTube account ID for event {EventId} is {AcctId}", evt.Id, acctId);
                    logger.LogInformation("Event {EventId} duration is {EventDuration} days", evt.Id, eventDuration);

                    defaultYoutubeStreams ??= new ConcurrentDictionary<string, Lazy<Task<ResolvedYoutubeStream?>>>(StringComparer.OrdinalIgnoreCase);
                    var defaultStream = await defaultYoutubeStreams.GetOrAdd(acctId,
                        id => new Lazy<Task<ResolvedYoutubeStream?>>(() => youtubeService.GetOrCreateDefaultStreamAsync(id, ct))).Value;
                    if (defaultStream is null)
                    {
                        logger.LogError(
                            "Could not resolve default YouTube stream key for account {AcctId}; skipping YouTube streams for event {EventId}",
                            acctId, evt.Id);
                        return;
                    }

                    // List of streams to be created
                    var youtubeStreams = new List<YoutubeIngestionInfo>();

                    // Create the streams
                    for (var day = 0; day <= eventDuration; day++)
                    {
                        var dayName = eventDuration > 0 ? (day == 0 ? "Practice Day" : $"Day {day}") : "";
                        var daySuffix = !string.IsNullOrEmpty(dayName) ? $" - {dayName}" : "";
                        var streamDate = evt.StartTime.AddDays(day + 1);
                        var streamTitle = $"{prefix} {evt.Name}{daySuffix}";
                        var thumbnail = await thumbnailService.DrawThumbnailAsync(program,
                            $"{evt.StartTime:yyyy} {program}", evt.Name, dayName);

                        logger.LogInformation(
                            "Creating YouTube stream for event {EventId} on day {Day} with title '{StreamTitle}' starting at {StreamDate}",
                            evt.Id, day, streamTitle, streamDate);

                        // Determine if a stream already exists and we should update, or create new.
                        // Look for existing streams
                        var exactExisting = existingStreams != null ?
                                      existingStreams.FindAll(es =>
                                          (es.Title != null && es.Title.EndsWith(daySuffix, StringComparison.OrdinalIgnoreCase))
                                          || DateTimeOffset.Compare(es.StartTime, streamDate) == 0)
                                          : [];

                        // 1. Stream exists if eventDuration is 0 and there is 1 existing stream
                        var exists1 = existingStreams != null &&
                                      eventDuration == 0 &&
                                      existingStreams.Count == 1;
                        // 2. Look for stream with identical suffixes or start dates
                        var exists2 = existingStreams != null && exactExisting.Count > 0;

                        YoutubeIngestionInfo? youtubeStream = null;
                        var isUpdate = false;
                        if (exists1 || exists2)
                        {
                            logger.LogInformation(
                                "Existing YouTube stream found for event {EventId} on day {Day}; updating stream",
                                evt.Id, day);

                            // Choose DB record to update
                            var existingToUpdate = exactExisting.FirstOrDefault() ?? (exists1 ? existingStreams![0] : null);

                            if (existingToUpdate != null && !string.IsNullOrWhiteSpace(existingToUpdate.InternalId))
                            {
                                youtubeStream = await youtubeService.UpdateExistingLiveStreamAsync(acctId, defaultStream,
                                    existingToUpdate.InternalId, streamTitle, description ?? string.Empty, streamDate,
                                    thumbnail, ct);
                            }

                            if (youtubeStream == null)
                            {
                                // Broadcast missing on YouTube (or no broadcast id); create a replacement and repoint the existing record
                                logger.LogInformation(
                                    "Could not update existing broadcast; creating new stream instead for event {EventId} day {Day}",
                                    evt.Id, day);
                                youtubeStream = await youtubeService.CreateNewLiveStreamAsync(acctId, defaultStream, streamTitle,
                                    description ?? string.Empty, streamDate, thumbnail, cancellationToken: ct);
                            }

                            // Update the db
                            if (youtubeStream != null && existingToUpdate != null)
                            {
                                try
                                {
                                    await dataContext.EventStreams.Where(es => es.Id == existingToUpdate.Id)
                                        .ExecuteUpdateAsync(s =>
                                                s.SetProperty(e => e.Title, streamTitle)
                                                    .SetProperty(e => e.StartTime, streamDate)
                                                    // TODO: we should put together StreamInfos first so we can ensure consistency
                                                    .SetProperty(e => e.EndTime, streamDate.AddDays(1))
                                                    .SetProperty(e => e.InternalId, youtubeStream.BroadcastId)
                                                    .SetProperty(e => e.Url,
                                                        $"https://www.youtube.com/embed/{youtubeStream.BroadcastId}")
                                                    .SetProperty(e => e.CaptionIngestionUrl, youtubeStream.CaptionIngestionUrl),
                                            cancellationToken: ct);
                                    isUpdate = true;
                                }
                                catch (Exception ex)
                                {
                                    logger.LogError(ex,
                                        "Failed to update EventStream record {EventStreamId} for event {EventId}",
                                        existingToUpdate.Id, evt.Id);
                                }
                            }
                        }
                        else
                        {
                            // We can't create a stream that starts earlier than the current time.  If the stream is BEFORE TODAY, we'll just ignore it.
                            // If the stream is for TODAY, we'll just set the start time to the nearest hour in the future.
                            if (streamDate < DateTime.UtcNow)
                            {
                                if (streamDate.Date < DateTime.UtcNow.Date)
                                {
                                    logger.LogInformation(
                                        "Skipping creation of YouTube stream for event {EventId} on day {Day} since start time {StreamDate} is in the past",
                                        evt.Id, day, streamDate);
                                    continue;
                                }

                                // set to nearest hour in future
                                var now = DateTime.UtcNow;
                                streamDate = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc).AddHours(1);
                                logger.LogInformation(
                                    "Adjusting YouTube stream start time for event {EventId} on day {Day} to nearest hour in future: {StreamDate}",
                                    evt.Id, day, streamDate);
                            }
                            logger.LogInformation("No existing YouTube stream found for event {EventId} on day {Day}; creating new stream", evt.Id, day);
                            youtubeStream = await youtubeService.CreateNewLiveStreamAsync(acctId, defaultStream, streamTitle,
                                description ?? string.Empty, streamDate, thumbnail, cancellationToken: ct);
                        }

                        if (youtubeStream != null)
                        {
                            youtubeStreams.Add(youtubeStream);
                            streams.Add(new StreamInfo
                            {
                                EmbedUrl = $"https://www.youtube.com/embed/{youtubeStream.BroadcastId}",
                                ChannelUrl = $"https://www.youtube.com/channel/{youtubeStream.ChannelId}",
                                StreamName = streamTitle,
                                StartTime = streamDate,
                                EndTime = streamDate.AddHours(24),
                                InternalId = youtubeStream.BroadcastId,
                                CaptionIngestionUrl = youtubeStream.CaptionIngestionUrl,
                                IsUpdate = isUpdate
                            });
                        }
                    }

                    // Only hand the default key to the cart if this run actually created/updated broadcasts bound to it
                    if (youtubeStreams.Count > 0)
                    {
                        rtmpUrl = defaultStream.RtmpIngestionAddress;
                        streamKey = defaultStream.StreamName;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error while creating YouTube stream(s) for event {EventId}", evt.Id);
                }
            }
            else
            {
                logger.LogError(
                    "Cannot create YouTube stream for event {EvtId}. Missing YoutubeService or ThumbnailService.",
                    evt.Id);
            }
        }

        // Update stream key if it is not empty
        if (!string.IsNullOrEmpty(streamKey))
        {
            // get the first av cart that is assigned to this route
            var cart = dataContext.AvCarts.FirstOrDefault(e => e.TruckRouteId == evt.TruckRoute.Id);
            if (cart != null)
            {
                cart.SetFirstStreamInfo(rtmpUrl, streamKey);
                await dataContext.SaveChangesAsync(ct);
                logger.LogInformation(
                    "Set stream 0 on cart {CartId} for event {EventId} to {RtmpUrl} with key ending '{KeySuffix}'",
                    cart.Id, evt.Id, rtmpUrl, streamKey.Length > 4 ? streamKey[^4..] : streamKey);
            }
            else
            {
                logger.LogWarning(
                    "No AV cart assigned to truck route {TruckRouteId}; stream key for event {EventId} not saved",
                    evt.TruckRoute.Id, evt.Id);
            }
        }

        if (streams.Any() && !string.IsNullOrEmpty(evt.Code) && evt.SyncSource == DataSources.FtcEvents)
        {
            var oaClient = services.GetService<OrangeAllianceDataClient>();
            if (oaClient != null)
            {
                // Attempt to find the TOA event key
                try
                {
                    var toaEventKey = await oaClient.GetEventKeyFromFTCEventsKey(evt.Code);
                    if (string.IsNullOrEmpty(toaEventKey))
                    {
                        logger.LogWarning(
                            "Could not find TOA event key for event {EventId} with FTCEvents key {FTCEventsKey}",
                            evt.Id, evt.Code);
                        return;
                    }

                    // Update the event stream
                    foreach (var (idx, stream) in streams.Index())
                    {
                        var streamSuffix = $"LS{idx + 1}";

                        var updateSuccess = await oaClient.UpdateEventStream(
                            toaEventKey,
                            stream.StreamName,
                            stream.StreamName,
                            provider,
                            stream.EmbedUrl,
                            stream.ChannelUrl,
                            stream.StartTime,
                            stream.EndTime,
                            streamSuffix);
                        if (updateSuccess)
                        {
                            logger.LogInformation(
                                "Successfully updated event stream for event {EventId} with FTCEvents key {FTCEventsKey}, stream suffix {StreamSuffix}",
                                evt.Id, evt.Code, streamSuffix);
                        }
                        else
                        {
                            logger.LogError(
                                "Failed to update event stream for event {EventId} with FTCEvents key {FTCEventsKey}, stream suffix {StreamSuffix}",
                                evt.Id, evt.Code, streamSuffix);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Unable to publish streams to TOA");
                }
            }
        }

        if (streams.Any())
        {
            try
            {

                streams.ForEach(s =>
                    {
                        // Don't push database record if this is an update
                        if (s.IsUpdate)
                        {
                            return;
                        }
                        var dbStream = new EventStream
                        {
                            EventId = evt.Id,
                            Channel = s.ChannelUrl,
                            InternalId = s.InternalId,
                            Platform = provider,
                            Title = s.StreamName,
                            Url = s.EmbedUrl,
                            StartTime = s.StartTime,
                            EndTime = s.EndTime,
                            CaptionIngestionUrl = s.CaptionIngestionUrl
                        };

                        dataContext.EventStreams?.Add(dbStream);
                    }
                );

                await dataContext.SaveChangesAsync(ct);
                logger.LogInformation("Inserted {Count} EventStream record(s) for event {EventId}", streams.Count, evt.Id);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to insert EventStream records for event {EventId}", evt.Id);
            }
        }
    }
    
    public async Task CreateEventStreams(Event[] events)
    {
        // Resolve each YouTube account's default stream key once for the whole batch
        var defaultYoutubeStreams = new ConcurrentDictionary<string, Lazy<Task<ResolvedYoutubeStream?>>>(StringComparer.OrdinalIgnoreCase);

        await Parallel.ForEachAsync(events, new ParallelOptions
        {
            MaxDegreeOfParallelism = 4
        }, async (evt, ct) =>
        {
            // DbContext isn't thread-safe, so give each parallel event its own scope (DataContext, YoutubeService, etc.)
            await using var scope = services.CreateAsyncScope();
            var scopedService = scope.ServiceProvider.GetRequiredService<EventStreamService>();
            await scopedService.CreateEventStreamFromRoute(evt, ct, defaultYoutubeStreams);
        });
    }

    /// <summary>
    /// Delete (or logically delete) a live event for the given EventStream id.
    /// For Twitch: rename the stream to "{channel_id}'s Live Stream" since Twitch broadcasts cannot be deleted.
    /// For YouTube: call into <see cref="YoutubeService.DeleteLiveBroadcastAsync"/> using the account email found on the truck route streaming config.
    /// If the provider action succeeds the EventStream record is removed from the database.
    /// </summary>
    public async Task<bool> DeleteLiveEventAsync(long eventStreamId, CancellationToken cancellationToken = default)
    {
        try
        {
            Event? evt = null;
    
            var stream = dataContext.EventStreams?.FirstOrDefault(s => s.Id == eventStreamId);
            if (stream == null)
            {
                logger.LogWarning("EventStream {StreamId} not found; nothing to delete", eventStreamId);
                return false;
            }

            switch (stream.Platform)
            {
                case Models.Enums.StreamPlatform.Twitch:
                    {
                        var twitchService = services.GetService<TwitchService>();
                        if (twitchService == null)
                        {
                            logger.LogError("TwitchService unavailable; cannot rename Twitch stream for EventStream {StreamId}", eventStreamId);
                            return false;
                        }

                        var channelId = stream.InternalId;
                        if (string.IsNullOrWhiteSpace(channelId))
                        {
                            logger.LogError("No channel id available for Twitch EventStream {StreamId}", eventStreamId);
                            return false;
                        }

                        var renameTitle = $"{channelId}'s Live Stream";
                        var renameSuccess = await twitchService.UpdateLivestreamInformation(channelId, renameTitle);
                        if (!renameSuccess)
                        {
                            logger.LogError("Failed to rename Twitch channel {ChannelId} for EventStream {StreamId}", channelId, eventStreamId);
                            return false;
                        }

                        // remove DB record
                        dataContext.EventStreams?.Remove(stream);
                        await dataContext.SaveChangesAsync(cancellationToken);
                        logger.LogInformation("Removed EventStream {StreamId} after Twitch rename", eventStreamId);
                        break;
                    }
                case Models.Enums.StreamPlatform.Youtube:
                    {
                        var youtubeService = services.GetService<YoutubeService>();
                        if (youtubeService == null)
                        {
                            logger.LogError("YoutubeService unavailable; cannot delete YouTube broadcast for EventStream {StreamId}", eventStreamId);
                            return false;
                        }

                        // Find the event -> truck route -> streaming config to get account email
                        evt = dataContext.Events.FirstOrDefault(e => e.Id == stream.EventId);
                        if (evt?.TruckRouteId == null)
                        {
                            logger.LogError("Could not resolve Event or TruckRoute for EventStream {StreamId}; cannot delete YouTube broadcast", eventStreamId);
                            return false;
                        }

                        var truckRoute = dataContext.TruckRoutes.FirstOrDefault(t => t.Id == evt.TruckRouteId.Value);
                        var acctEmail = truckRoute?.StreamingConfig?.Channel_Id;
                        if (string.IsNullOrWhiteSpace(acctEmail))
                        {
                            logger.LogError("No YouTube account id/email found on TruckRoute for EventStream {StreamId}; cannot delete broadcast", eventStreamId);
                            return false;
                        }

                        var broadcastId = stream.InternalId;
                        if (string.IsNullOrWhiteSpace(broadcastId))
                        {
                            logger.LogError("No broadcast id (InternalId) on EventStream {StreamId}; cannot delete YouTube broadcast", eventStreamId);
                            return false;
                        }

                        var deleted = await youtubeService.DeleteLiveBroadcastAsync(acctEmail, broadcastId, cancellationToken);
                        if (!deleted)
                        {
                            logger.LogError("YouTube DeleteLiveBroadcastAsync failed for broadcast {BroadcastId} (EventStream {StreamId})", broadcastId, eventStreamId);
                            return false;
                        }

                        dataContext.EventStreams?.Remove(stream);
                        await dataContext.SaveChangesAsync(cancellationToken);
                        logger.LogInformation("Removed EventStream {StreamId} after YouTube broadcast deletion", eventStreamId);
                        break;
                    }
            }

            // Attempt to delete the stream from TOA if applicable
            if (evt == null)
            {
                evt = dataContext.Events?.FirstOrDefault(e => e.Id == stream.EventId);
            }

            if (evt != null && !string.IsNullOrEmpty(evt.Code) && evt.SyncSource == Models.Enums.DataSources.FtcEvents)
            {
                var oaClient = services.GetService<OrangeAllianceDataClient>();
                if (oaClient != null)
                {
                    try
                    {
                        // Attempt to find the TOA event key
                        var toaEventKey = await oaClient.GetEventKeyFromFTCEventsKey(evt.Code);
                        if (!string.IsNullOrEmpty(toaEventKey))
                        {
                            var streams = await oaClient.GetEventStreams(toaEventKey);
                            if (streams != null)
                            {
                                // iterate over streams
                                foreach (var toaStream in streams)
                                {
                                    if (toaStream == null) continue;
                                    try
                                    {
                                        if (toaStream.stream_name == stream.Title)
                                        {
                                            if (!string.IsNullOrWhiteSpace(toaStream.stream_key))
                                            {
                                                await oaClient.DeleteEventStream(toaStream.stream_key);
                                                logger.LogInformation("Deleted TOA event stream {StreamKey} for EventStream {StreamId}", toaStream.stream_key, eventStreamId);
                                            }
                                            else
                                            {
                                                logger.LogWarning("TOA stream matched by URL but has no stream_key; cannot delete (EventStream {StreamId})", eventStreamId);
                                            }
                                        }
                                    }
                                    catch (Exception innerEx)
                                    {
                                        logger.LogWarning(innerEx, "Failed to delete TOA event stream {StreamKey} for EventStream {StreamId}", toaStream.stream_key, eventStreamId);
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // Do not fail entire operation for TOA client errors; log and continue
                        logger.LogWarning(ex, "Failed to synchronize deletion with OrangeAlliance for event {EventCode}; continuing", evt.Code);
                    }
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error deleting live event for EventStream {StreamId}", eventStreamId);
            return false;
        }
    }

}

public class StreamInfo
{
    public required string EmbedUrl { get; set; }
    public required string ChannelUrl { get; set; }
    public required string StreamName { get; set; }
    public required DateTime StartTime { get; set; }
    public required DateTime EndTime { get; set; }
    public required string? InternalId { get; set; }
    public string? CaptionIngestionUrl { get; set; }
    public required bool IsUpdate { get; set; }
}