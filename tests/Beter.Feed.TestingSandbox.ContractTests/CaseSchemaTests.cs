using System.Text.Json.Nodes;
using LateApexEarlySpeed.Json.Schema;

namespace Beter.Feed.TestingSandbox.ContractTests;

public class CaseSchemaTests
{
    private const string ReshapedCase1001 = "schemas/case/examples/1001.excerpt.json";
    private const string FaultDirectivesCase = "schemas/case/examples/fault-directives.json";
    private const string ConnectionHoldCase = "schemas/case/examples/connection-hold.json";
    private const string RecoveryRequestCase = "schemas/case/examples/recovery-request.json";

    private static readonly JsonValidator CaseSchema = ContractFiles.ValidatorOf(ContractFiles.CaseSchema);

    [Fact]
    public void Reshaped_case_1001_validates_against_the_case_schema()
    {
        var reshaped = ContractFiles.Load(ReshapedCase1001);

        Assert.Null(CaseSchema.Failure(reshaped));
        Assert.Equal(1001, reshaped["caseId"]!.GetValue<int>());
        Assert.Equal(
            new[] { "incident", "scoreboard", "time_table", "trading" },
            reshaped["script"]!.AsArray().Select(entry => entry!["channel"]!.GetValue<string>()).Distinct().Order());
    }

    [Fact]
    public void Case_with_the_three_fault_directives_validates()
    {
        var sample = ContractFiles.Load(FaultDirectivesCase);
        var directives = sample["script"]!.AsArray().Where(entry => entry!["directive"] is not null).ToArray();

        Assert.Null(CaseSchema.Failure(sample));
        Assert.Equal(
            new[] { "connectionDrop", "heartbeatStop", "heartbeatResume" },
            directives.Select(entry => entry!["directive"]!.GetValue<string>()));
        Assert.Contains(directives, entry => entry!["after"]?["event"]?.GetValue<string>() == "snapshotServed");
    }

    [Fact]
    public void Case_without_a_sport_validates()
    {
        var sample = ContractFiles.Load(FaultDirectivesCase);
        sample.AsObject().Remove("sport");

        Assert.Null(CaseSchema.Failure(sample));
    }

    [Fact]
    public void Case_with_an_unknown_directive_is_rejected()
    {
        var sample = ContractFiles.Load(FaultDirectivesCase);
        Directive(sample, "heartbeatStop")["directive"] = "clientDisconnect";

        Assert.NotNull(CaseSchema.Failure(sample));
    }

    [Fact]
    public void Directive_with_both_at_and_after_is_rejected()
    {
        var sample = ContractFiles.Load(FaultDirectivesCase);
        Directive(sample, "heartbeatStop")["after"] = new JsonObject { ["event"] = "snapshotServed", ["batch"] = 1 };

        Assert.NotNull(CaseSchema.Failure(sample));
    }

    [Fact]
    public void Case_with_a_connection_hold_and_its_release_validates()
    {
        var sample = ContractFiles.Load(ConnectionHoldCase);

        Assert.Null(CaseSchema.Failure(sample));
        Assert.Equal(
            new[] { "connectionHold", "connectionRelease" },
            sample["script"]!.AsArray()
                .Where(entry => entry!["directive"] is not null)
                .Select(entry => entry!["directive"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("connectionHold")]
    [InlineData("connectionRelease")]
    public void Connection_hold_or_release_that_waits_for_a_snapshot_batch_is_rejected(string directive)
    {
        var sample = ContractFiles.Load(ConnectionHoldCase);
        var entry = Directive(sample, directive);
        entry.Remove("at");
        entry["after"] = new JsonObject { ["event"] = "snapshotServed", ["batch"] = 1 };

        Assert.NotNull(CaseSchema.Failure(sample));
    }

    [Fact]
    public void Case_with_a_retention_end_and_a_recovery_wait_validates()
    {
        var sample = ContractFiles.Load(RecoveryRequestCase);

        Assert.Null(CaseSchema.Failure(sample));
        Assert.Equal(7000, Directive(sample, "retentionEnd")["at"]!.GetValue<int>());
        Assert.Equal(10000, Directive(sample, "recoveryWait")["at"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("retentionEnd")]
    [InlineData("recoveryWait")]
    public void Retention_end_or_recovery_wait_takes_at_alone(string directive)
    {
        var withChannels = ContractFiles.Load(RecoveryRequestCase);
        Directive(withChannels, directive)["channels"] = new JsonArray("trading");
        var withAfter = ContractFiles.Load(RecoveryRequestCase);
        Directive(withAfter, directive).Remove("at");
        Directive(withAfter, directive)["after"] = new JsonObject { ["event"] = "snapshotServed", ["batch"] = 1 };
        var withoutAt = ContractFiles.Load(RecoveryRequestCase);
        Directive(withoutAt, directive).Remove("at");

        Assert.NotNull(CaseSchema.Failure(withChannels));
        Assert.NotNull(CaseSchema.Failure(withAfter));
        Assert.NotNull(CaseSchema.Failure(withoutAt));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3, true)]
    public void Exposed_directive_has_channels_unless_it_names_none(int scriptIndex, bool namesNone)
    {
        var sample = ContractFiles.Load(RecoveryRequestCase);
        var exposed = sample["exposes"]!["directives"]!.AsArray().Single(entry => entry!["scriptIndex"]!.GetValue<int>() == scriptIndex)!;
        exposed["channels"] = namesNone ? new JsonArray("trading") : new JsonArray();

        Assert.NotNull(CaseSchema.Failure(sample));
    }

    [Theory]
    [InlineData("connectionHold")]
    [InlineData("connectionRelease")]
    public void Connection_hold_or_release_without_channels_is_rejected(string directive)
    {
        var sample = ContractFiles.Load(RecoveryRequestCase);
        Directive(sample, directive).Remove("channels");

        Assert.NotNull(CaseSchema.Failure(sample));
    }

    [Fact]
    public void Directive_without_channels_is_rejected()
    {
        var sample = ContractFiles.Load(FaultDirectivesCase);
        Directive(sample, "connectionDrop").Remove("channels");

        Assert.NotNull(CaseSchema.Failure(sample));
    }

    [Fact]
    public void Case_with_an_unknown_field_is_rejected()
    {
        var sample = ContractFiles.Load(FaultDirectivesCase);
        sample["messages"] = new JsonArray();

        Assert.NotNull(CaseSchema.Failure(sample));
    }

    [Fact]
    public void Case_file_without_its_id_is_rejected()
    {
        var sample = ContractFiles.Load(FaultDirectivesCase);
        sample.AsObject().Remove("caseId");

        Assert.NotNull(CaseSchema.Failure(sample));
    }

    private static JsonObject Directive(JsonNode sample, string directive) =>
        sample["script"]!.AsArray()
            .Single(entry => entry!["directive"]?.GetValue<string>() == directive)!
            .AsObject();
}
