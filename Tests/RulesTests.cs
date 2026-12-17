using Microsoft.Extensions.Configuration;

namespace Tests;

public class RulesTests
{
    static readonly DateTimeOffset Older = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    static readonly Member Baseline = new("test", null, null, null, null, "en", "(212) 555-0100",
        "team", 2, ["EED"], Older, "reached", "N", "active");

    [Fact]
    public void LatestEventWinsButNullDoesNotEraseKnownFields()
    {
        var newer = Baseline with
        {
            LastContactAt = Older.AddDays(1), CareManager = "changed", Phone = null, OpenGaps = []
        };
        var undated = Baseline with { LastContactAt = null, LastContactOutcome = null, RiskTier = 4 };
        var first = Rules.Merge([newer, undated, Baseline], []);
        var second = Rules.Merge([Baseline, undated, newer], []);
        Assert.Equal(Rules.Hash(first), Rules.Hash(second));
        Assert.Equal("changed", first.Profile.CareManager);
        Assert.Equal(Baseline.Phone, first.Profile.Phone);
        Assert.Equal(2, first.Profile.RiskTier);
        Assert.Contains("no_open_gap", first.Reasons);
    }

    [Fact]
    public void EqualTimesUseLowestHashInEitherOrder()
    {
        var other = Baseline with { CareManager = "changed" };
        var expected = string.CompareOrdinal(Rules.Hash(other), Rules.Hash(Baseline)) < 0 ? other : Baseline;
        Assert.Equal(expected.CareManager, Rules.Merge([other, Baseline], []).Profile.CareManager);
        Assert.Equal(expected.CareManager, Rules.Merge([Baseline, other], []).Profile.CareManager);
    }

    [Theory]
    [InlineData("Y")]
    [InlineData(" yes ")]
    [InlineData("TRUE")]
    [InlineData("1")]
    public void OptOutAndDeathSurviveNewerActiveRows(string value)
    {
        var old = Baseline with { EnrollmentStatus = "deceased", OutreachOptOut = value };
        var current = Baseline with { LastContactAt = Older.AddDays(1) };
        var golden = Rules.Merge([current, old, old], []);
        Assert.Equal("deceased", golden.Profile.EnrollmentStatus);
        Assert.Equal("yes", golden.Profile.OutreachOptOut);
        Assert.Contains("conflicting_consent", golden.Reasons);
        Assert.Contains("opted_out", golden.Reasons);
        Assert.Contains("deceased", golden.Reasons);
        Assert.Empty(Rules.Worklist([golden]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("?")]
    public void UnknownConsentFailsClosedEvenWithExplicitNo(string? value)
    {
        var result = Rules.Merge([Baseline, Baseline with { OutreachOptOut = value }], []);
        Assert.Contains("unknown_consent", result.Reasons);
        Assert.Empty(Rules.Worklist([result]));
    }

    [Fact]
    public void MatchOnlySupportedOpenMeasures()
    {
        var result = Rules.Merge([Baseline with { OpenGaps = ["BCS-E", "EED", "AWV", "EED"] }], ["BCS-E", "AWV"]);
        Assert.Equal(["EED"], result.Profile.OpenGaps!);
        Assert.Empty(result.Reasons);
    }

    [Fact]
    public void PriorityFiltersFirstThenRiskGapCountOldestAndOrdinalId()
    {
        Golden Make(string id, int risk, DateTimeOffset? time = null, bool two = false) =>
            new(Baseline with { MbrId = id, RiskTier = risk, LastContactAt = time,
                OpenGaps = two ? ["EED", "BCS-E"] : ["EED"] }, []);
        Golden[] input = [Make("a", 1, null, true), Make("c", 2, Older), Make("b", 2, Older),
            Make("d", 2, Older.AddDays(1)), Make("e", 2), Make("f", 2, Older, true),
            Make("g", 4, Older), Make("excluded", 4) with { Reasons = ["wrong_number"] }];
        string[] expected = ["g", "f", "e", "b", "c", "d", "a"];
        Assert.Equal(expected, Rules.Worklist(input).Select(x => x.Profile.MbrId));
        Assert.Equal(expected, Rules.Worklist(input.Reverse()).Select(x => x.Profile.MbrId));
    }

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = Older;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void CredentialsMustBeUniqueAndSessionsSlideUntilFifteenIdleMinutes()
    {
        var clock = new Clock();
        var sessions = new Sessions(clock);
        var config = new ConfigurationManager();
        var secret = Guid.NewGuid().ToString("N");
        config["AccessKeys:tenant"] = secret;
        Assert.Null(sessions.Start(config, "invalid"));
        var token = Assert.IsType<string>(sessions.Start(config, secret));
        clock.Now = clock.Now.AddMinutes(14);
        Assert.Equal("tenant", sessions.Authenticate(token));
        clock.Now = clock.Now.AddMinutes(14);
        Assert.Equal("tenant", sessions.Authenticate(token));
        clock.Now = clock.Now.AddMinutes(15);
        Assert.Null(sessions.Authenticate(token));
        config["AccessKeys:other"] = secret;
        Assert.Null(sessions.Start(config, secret));
        config["AccessKeys:other"] = null;
        config["OperatorKeys:tenant"] = secret;
        Assert.Null(sessions.Start(config, secret));
    }
}
