using System.Text.Json.Nodes;
using LateApexEarlySpeed.Json.Schema;

namespace Beter.Feed.TestingSandbox.ContractTests;

public class RunOutputSchemaTests
{
    private const string Examples = "schemas/run-output/v1/examples/";

    private static readonly JsonValidator RunSchema = ContractFiles.ValidatorOf(ContractFiles.RunSchema);
    private static readonly JsonValidator MessageSchema = ContractFiles.ValidatorOf(ContractFiles.MessageSchema);
    private static readonly JsonValidator EventSchema = ContractFiles.ValidatorOf(ContractFiles.EventSchema);

    [Fact]
    public void Sample_run_manifest_validates()
    {
        Assert.Null(RunSchema.Failure(ContractFiles.Load(Examples + "run.json")));
    }

    [Fact]
    public void Sample_message_line_validates()
    {
        var lines = Lines("messages.jsonl");

        Assert.Single(lines);
        Assert.All(lines, line => Assert.Null(MessageSchema.Failure(line)));
    }

    [Fact]
    public void Sample_event_lines_validate()
    {
        var lines = Lines("events.jsonl");

        Assert.Equal(12, lines.Length);
        Assert.All(lines, line => Assert.Null(EventSchema.Failure(line)));
    }

    [Fact]
    public void Run_manifest_of_a_case_without_a_sport_validates()
    {
        var manifest = ContractFiles.Load(Examples + "run.json");
        manifest["case"]!.AsObject().Remove("sport");

        Assert.Null(RunSchema.Failure(manifest));
    }

    [Fact]
    public void Run_manifest_with_an_apiKey_that_is_not_a_GUID_is_rejected()
    {
        var manifest = ContractFiles.Load(Examples + "run.json");
        manifest["apiKey"] = "not-a-guid";

        Assert.NotNull(RunSchema.Failure(manifest));
    }

    [Fact]
    public void Run_manifest_with_an_unknown_status_is_rejected()
    {
        var manifest = ContractFiles.Load(Examples + "run.json");
        manifest["status"] = "passed";

        Assert.NotNull(RunSchema.Failure(manifest));
    }

    [Fact]
    public void Message_line_without_its_payload_is_rejected()
    {
        var line = Lines("messages.jsonl")[0];
        line.AsObject().Remove("payload");

        Assert.NotNull(MessageSchema.Failure(line));
    }

    [Fact]
    public void Connected_event_without_its_connection_is_rejected()
    {
        var connected = Lines("events.jsonl").First(line => line["kind"]!.GetValue<string>() == "connected");
        connected.AsObject().Remove("connectionId");

        Assert.NotNull(EventSchema.Failure(connected));
    }

    [Fact]
    public void Message_line_of_the_initial_state_has_no_script_index()
    {
        var line = Lines("messages.jsonl")[0];
        line["scriptIndex"] = null;

        Assert.Null(MessageSchema.Failure(line));
    }

    [Fact]
    public void Connected_event_of_a_connection_that_named_no_batch_size_validates()
    {
        var connected = Lines("events.jsonl").First(line => line["kind"]!.GetValue<string>() == "connected");
        connected["snapshotBatchSize"] = null;

        Assert.Null(EventSchema.Failure(connected));
    }

    [Theory]
    [InlineData("heartbeatStopped")]
    [InlineData("heartbeatResumed")]
    public void Heartbeat_event_without_its_channels_is_rejected(string kind)
    {
        var heartbeat = Lines("events.jsonl").First(line => line["kind"]!.GetValue<string>() == kind);
        heartbeat.AsObject().Remove("channels");

        Assert.NotNull(EventSchema.Failure(heartbeat));
    }

    [Theory]
    [InlineData("connectionHeld")]
    [InlineData("connectionReleased")]
    public void Connection_hold_event_without_its_script_index_is_rejected(string kind)
    {
        var held = Lines("events.jsonl").First(line => line["kind"]!.GetValue<string>() == kind);
        Assert.Null(EventSchema.Failure(held));
        held.AsObject().Remove("scriptIndex");

        Assert.NotNull(EventSchema.Failure(held));
    }

    [Fact]
    public void Manifest_with_a_hold_not_yet_released_validates_and_one_without_its_release_instant_is_rejected()
    {
        var manifest = ContractFiles.Load(Examples + "run.json");
        var hold = manifest["summary"]!["connectionHolds"]![0]!.AsObject();
        hold["releasedAt"] = null;
        hold["returnedAt"] = null;
        Assert.Null(RunSchema.Failure(manifest));

        hold.Remove("releasedAt");

        Assert.NotNull(RunSchema.Failure(manifest));
    }

    private static JsonNode[] Lines(string name) =>
        ContractFiles.ReadText(Examples + name)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonNode.Parse(line)!)
            .ToArray();
}
