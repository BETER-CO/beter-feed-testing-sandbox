using System.Globalization;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Models.Incidents;
using Beter.Feed.TestingSandbox.Models.Scoreboards;
using Beter.Feed.TestingSandbox.Models.TimeTableItems;
using Beter.Feed.TestingSandbox.Models.TradingInfos;
using Beter.Feed.TestingSandbox.Server.Runs;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// The times a run delivers for the cases of <c>cases/</c> that hold two matches or a
/// deleted match, read from the case files of the repository.
/// </summary>
public class CaseSetRunTimesTests
{
    private static readonly DateTimeOffset StartedAt = new(2026, 11, 12, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1026, 1)]
    [InlineData(1026, 20)]
    [InlineData(1028, 1)]
    [InlineData(1028, 20)]
    public void ARunOfTwoMatchesWithOneRecordedStart_DeliversOneStartDate_AndDeletesTheFirstBeforeTheSecondAppears(int caseId, double acceleration)
    {
        var matches = TimeTableOf(caseId, acceleration).GroupBy(item => item.Id).ToArray();

        Assert.Equal(2, matches.Length);
        Assert.Single(matches.SelectMany(match => match).Select(item => item.StartDate).Distinct());
        var deleted = Assert.Single(matches[0], item => item.Deleted is not null);
        Assert.All(matches[1], item => Assert.Null(item.Deleted));
        Assert.True(deleted.Deleted < DateTimeOffset.FromUnixTimeMilliseconds(matches[1].First().Timestamp).UtcDateTime);
    }

    [Theory]
    [InlineData(1007, 1)]
    [InlineData(1026, 1)]
    [InlineData(1028, 20)]
    [InlineData(1039, 20)]
    public void ARun_DeliversDeletedAtTheTimestampOfItsItem(int caseId, double acceleration)
    {
        var deleted = Assert.Single(TimeTableOf(caseId, acceleration), item => item.Deleted is not null);

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(deleted.Timestamp).UtcDateTime, deleted.Deleted);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1026)]
    [InlineData(1028)]
    public void ARunOfTwoMatches_MovesEveryTimeOfAChannelByOneDistance_SoTheRecordedOrderIsKept(int caseId)
    {
        using var script = CaseScript.Parse(JsonDocument.Parse(File.ReadAllBytes(CaseFile(caseId))));
        var rewriter = new PlaybackRewriter(StartedAt, 1, new OffsetSequence(), script.Bases);
        var distances = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);
        var matches = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in script.Timeline.Where(entry => entry.MessageType is ChannelNames.Timetable or ChannelNames.Trading or ChannelNames.Scoreboard or ChannelNames.Incident))
        {
            var recorded = entry.Value.EnumerateArray().Select(item => RecordedTime(item, entry.MessageType)).ToArray();
            matches.UnionWith(entry.Value.EnumerateArray().Select(item => item.GetProperty("id").GetString()));
            var delivered = rewriter.Rewrite(entry).Payload switch
            {
                TimeTableItemModel[] items => items.Select(item => item.Timestamp).ToArray(),
                TradingInfoModel[] items => items.Select(item => item.Timestamp).ToArray(),
                ScoreBoardModel[] items => items.Select(item => item.Timestamp).ToArray(),
                IncidentModel[] items => items.Select(item => new DateTimeOffset(item.Date).ToUnixTimeMilliseconds()).ToArray(),
                var other => throw new InvalidOperationException(other.GetType().Name),
            };
            if (!distances.TryGetValue(entry.MessageType, out var ofChannel))
            {
                distances[entry.MessageType] = ofChannel = [];
            }

            ofChannel.UnionWith(recorded.Zip(delivered, (before, after) => after - before));
        }

        Assert.Equal(2, matches.Count);
        Assert.All(distances.Values, ofChannel => Assert.Single(ofChannel));
    }

    private static long RecordedTime(JsonElement item, string channel) => channel == ChannelNames.Incident
        ? DateTimeOffset.Parse(item.GetProperty("date").GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUnixTimeMilliseconds()
        : item.GetProperty("timestamp").GetInt64();

    private static TimeTableItemModel[] TimeTableOf(int caseId, double acceleration)
    {
        using var script = CaseScript.Parse(JsonDocument.Parse(File.ReadAllBytes(CaseFile(caseId))));
        var rewriter = new PlaybackRewriter(StartedAt, acceleration, new OffsetSequence(), script.Bases);
        return script.Timeline
            .Where(entry => !entry.IsDirective)
            .Select(rewriter.Rewrite)
            .Select(message => message.Payload)
            .OfType<TimeTableItemModel[]>()
            .SelectMany(items => items)
            .ToArray();
    }

    private static string CaseFile(int caseId)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Beter.Feed.TestingSandbox.sln")))
            {
                return Path.Combine(directory.FullName, "cases", $"{caseId}.json");
            }
        }

        throw new DirectoryNotFoundException($"No directory above {AppContext.BaseDirectory} holds Beter.Feed.TestingSandbox.sln.");
    }
}
