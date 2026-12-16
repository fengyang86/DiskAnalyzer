using System.Collections.Generic;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning.Rules;
using Xunit;

namespace DiskAnalyzer.Tests.Rules;

public class RuleValidatorTests
{
    private static CleanRule ValidRule(string? id = "test.rule") => new()
    {
        Id = id!,
        Name = "测试规则",
        Description = "测试用",
        Risk = RiskLevel.Safe,
        Locations = new List<LocationRule>
        {
            new() { Root = "%LOCALAPPDATA%", Match = "Some/App" },
        },
    };

    [Fact]
    public void ValidRule_Passes()
    {
        Assert.Empty(RuleValidator.Validate(ValidRule(), allowAbsoluteRoots: false));
    }

    [Theory]
    [InlineData("../../..")]
    [InlineData("Some/../../..")]
    public void Match_WithParentTraversalSegment_IsRejected(string match)
    {
        // Without this, root=%LOCALAPPDATA% + match=../../.. escapes the Root whitelist to C:\.
        var rule = ValidRule();
        rule.Locations[0] = new LocationRule { Root = "%LOCALAPPDATA%", Match = match };
        var errors = RuleValidator.Validate(rule, allowAbsoluteRoots: false);
        Assert.Contains(errors, e => e.Contains(".."));
    }

    [Fact]
    public void Locations_WithNullEntry_ReportsErrorInsteadOfThrowing()
    {
        var rule = ValidRule();
        rule.Locations.Add(null!);
        var errors = RuleValidator.Validate(rule, allowAbsoluteRoots: false);
        Assert.Contains(errors, e => e.Contains("null"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-bad")]
    [InlineData("has space")]
    public void InvalidId_Rejected(string? id)
    {
        var errors = RuleValidator.Validate(ValidRule(id), allowAbsoluteRoots: false);
        Assert.Contains(errors, e => e.Contains("Id"));
    }

    [Fact]
    public void OverlongId_Rejected()
    {
        var errors = RuleValidator.Validate(ValidRule(new string('x', 70)), allowAbsoluteRoots: false);
        Assert.Contains(errors, e => e.Contains("Id"));
    }

    [Fact]
    public void NonWhitelistedRoot_RejectedForBuiltIn()
    {
        var rule = ValidRule();
        rule.Locations[0] = new LocationRule { Root = "D:\\SomeDir", Match = "Cache" };
        var errors = RuleValidator.Validate(rule, allowAbsoluteRoots: false);
        Assert.Contains(errors, e => e.Contains("白名单"));
    }

    [Fact]
    public void AbsoluteRoot_AllowedForUserRules()
    {
        var rule = ValidRule();
        rule.Locations[0] = new LocationRule { Root = "D:\\SomeDir", Match = "Cache" };
        Assert.Empty(RuleValidator.Validate(rule, allowAbsoluteRoots: true));
    }

    [Fact]
    public void EmptyLocations_Rejected()
    {
        var rule = new CleanRule
        {
            Id = "test.rule", Name = "测试规则", Description = "测试用", Risk = RiskLevel.Safe,
            Locations = new List<LocationRule>(),
        };
        Assert.Contains(RuleValidator.Validate(rule, allowAbsoluteRoots: false), e => e.Contains("Location"));
    }

    [Fact]
    public void InvalidGlob_Rejected()
    {
        var rule = ValidRule();
        rule.Locations[0] = new LocationRule { Root = "%LOCALAPPDATA%", Match = "a/{b" };
        Assert.Contains(RuleValidator.Validate(rule, allowAbsoluteRoots: false), e => e.Contains("花括号"));
    }

    [Fact]
    public void NegativeMinAge_Rejected()
    {
        var rule = ValidRule();
        rule.Locations[0] = new LocationRule
        {
            Root = "%LOCALAPPDATA%",
            Match = "App",
            Filter = new Filter { MinAgeDays = -1 },
        };
        Assert.Contains(RuleValidator.Validate(rule, allowAbsoluteRoots: false), e => e.Contains("MinAgeDays"));
    }
}
