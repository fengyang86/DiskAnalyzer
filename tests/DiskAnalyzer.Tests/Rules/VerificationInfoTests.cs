using System;
using System.Collections.Generic;
using System.Linq;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning.Rules;
using Xunit;

namespace DiskAnalyzer.Tests.Rules;

/// <summary>规则可信度（实测验证标记）的计算与展示。</summary>
public class VerificationInfoTests
{
    private static CleanRule Rule(VerificationLevel level, string? verifiedOn) => new()
    {
        Id = "t.rule", Name = "测试", Description = "测试", Risk = RiskLevel.Safe,
        Verification = level,
        LastVerified = verifiedOn,
        VerifiedEnvironment = "Windows 11",
        VerifiedBy = "tester",
        Locations = new List<LocationRule> { new() { Root = "%TEMP%", Match = "" } },
    };

    [Fact]
    public void Unverified_WhenLevelUnverified()
    {
        var rule = Rule(VerificationLevel.Unverified, "2026-12-14");
        Assert.Equal(VerificationInfo.Trust.Unverified, VerificationInfo.Evaluate(rule));
        Assert.Contains("未实测", VerificationInfo.Badge(rule));
    }

    [Fact]
    public void Unverified_WhenVerifiedButNoDate()
    {
        // 声称验证但没日期 → 视为不可信
        var rule = Rule(VerificationLevel.OfficialVerified, null);
        Assert.Equal(VerificationInfo.Trust.Unverified, VerificationInfo.Evaluate(rule));
    }

    [Fact]
    public void Verified_WithinStaleWindow()
    {
        var today = new DateTime(2026, 12, 14);
        var rule = Rule(VerificationLevel.OfficialVerified, "2026-12-01");
        Assert.Equal(VerificationInfo.Trust.Verified, VerificationInfo.Evaluate(rule, today));
        Assert.Contains("已实测", VerificationInfo.Badge(rule));
    }

    [Fact]
    public void Stale_AfterStaleDays()
    {
        var today = new DateTime(2026, 12, 14);
        var rule = Rule(VerificationLevel.OfficialVerified, "2026-01-01");   // 超过 180 天
        Assert.Equal(VerificationInfo.Trust.Stale, VerificationInfo.Evaluate(rule, today));
        Assert.Contains("待复核", VerificationInfo.Badge(rule));
    }

    [Fact]
    public void Detail_IncludesEnvironmentAndVerifier()
    {
        var rule = Rule(VerificationLevel.OfficialVerified, "2026-12-14");
        var detail = VerificationInfo.Detail(rule);
        Assert.Contains("2026-12-14", detail);
        Assert.Contains("Windows 11", detail);
        Assert.Contains("tester", detail);
    }

    [Fact]
    public void Detail_ForUnverified_SaysNotTested()
    {
        var rule = Rule(VerificationLevel.Unverified, null);
        Assert.Contains("尚未", VerificationInfo.Detail(rule));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("not-a-date", false)]
    [InlineData("2026-13-45", false)]
    [InlineData("2026-12-14", true)]
    public void ParseDate_HandlesFormats(string input, bool valid)
    {
        var parsed = VerificationInfo.ParseDate(input);
        Assert.Equal(valid, parsed.HasValue);
    }

    [Fact]
    public void BuiltInRules_SplitIntoVerifiedAndUnverified()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "DiskAnalyzer.Verify." + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            var (rules, errors) = RuleLoader.LoadAll(dir);
            Assert.Empty(errors);

            var verified = rules.Count(r => VerificationInfo.Evaluate(r.Rule) == VerificationInfo.Trust.Verified);
            var unverified = rules.Count(r => VerificationInfo.Evaluate(r.Rule) == VerificationInfo.Trust.Unverified);

            // 本机实测过的规则至少 15 条；未安装的软件保持未验证（诚实标注）
            Assert.True(verified >= 15, $"expected >=15 verified, got {verified}");
            Assert.True(unverified > 0, "some rules should be honestly marked unverified");
            Assert.Equal(rules.Count, verified + unverified);   // 无过期规则（刚验证过）
        }
        finally { try { System.IO.Directory.Delete(dir, true); } catch { } }
    }
}
