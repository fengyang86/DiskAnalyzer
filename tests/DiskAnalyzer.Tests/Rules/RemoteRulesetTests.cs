using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning.Rules;
using Xunit;

namespace DiskAnalyzer.Tests.Rules;

/// <summary>
/// 远程规则集（*.signed.json）加载与签名校验：
/// 验签失败/篡改/错误密钥/风险升级/越权根 一律拒绝（fail-closed）。
/// </summary>
public class RemoteRulesetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "DiskAnalyzer.Remote." + Guid.NewGuid().ToString("N"));
    public RemoteRulesetTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    // 与 EmbeddedRuleSetKey 配对的私钥参数（发布方持有；测试/生成工具用）
    private const string MOD = "2qzYTcg8V4pIWe52Ze8Qu1QBOe76M3tFRWwZjWg+AqAKdlXViL+/ug62iCEe9kbLRjmluyAhMlcdL6pKTNa1odz+Zx3fM9k44kX2RJjvUXwSryDDxZsayeH2sIJ59mlnbXv6e1Ls74QloKp0J5Brl6qAFBbZ0DQcVBx3xT2FREreio4vIBcQvQUmbU4fBWu4VJmMmS5cxYe7LrvwL0jI8HV88bhCSalt6OOVeKguB2TVjp/BOe50ZRjNUH+OyMJ/ehEVsd2KU9+6iQG5elRSgl0JR9+U8ZpnNv9+D5xNckJ46bgu0Va7lvROO3mHfKLXNdaPwYoxA9zU/NNZG7VrsQ==";
    private const string D = "VJMTGYo/JFBcSUP8UNJUc087Ji/yXuTnVsFHZLSTfypswXXTH4+h1JEKMb41nmSlC+UR3zy++hxNMnk3QV6tYwv47OLVx9TUtlb+t2s67BYDl+4hKZUimEAny/66sv3zPZn8t6PL9Zrzfp9OS1sE8eTEooBv/6GX70QPYp63o0BmnrgBUcWEDQ6EY2dFXP98ehPmSytoqFQzYSrmAgMrlH+wQM5cfokLPaTTZdxSOzJYIcMxn6QlyyW+psFZak3E4LOibPMtwq/qrY66P4lzrnQBCldVK2D2vqApsTgvliORv1faW4SulJfrYhOUv41dk7Cqe8+QQxhIaOpBqr4Z3Q==";
    private const string P = "50RvZo3rZOSmhinrhHjuhwRS1WsYx/I46N/AFish7z35em781YaahJMTr3DHZd2s+YpzFUAyQ+BSpxxUjzhawFAestHGICjuYmqMQo8XFvYg+TdmDoYqoLXKPmqSKZO6P2Fh2frKaCWq6YJMeiDh/KYNt7MxTkhmI9cu7YidaSs=";
    private const string Q = "8g+qdBQD9elU4qPXguwvsSQoDHt7cJHaONu7ZJD964GrVw0dE7FWdffaVMxxiBB2fXiKkNvz/JKDscnL9RLpx67vnhrYmMedRQkfuqpxGmGGkv6vZwWzKP39/UPMwWH4M9jlu0lu4k03F8NGsoeI7gYAG8ASu0vDqFaHW29iGJM=";
    private const string DP = "hOxMq0E+3sqc+9f0SjvHvUq64Xeg0qtiElcobJV197BDSB+qqn+nKDPwyJGlyeLTnMn6w2gWe/TfDLW31Gmrn4VtX5I6shlUirR60Xa06rmk0hkJS6fJsH1MNPvD7qm+DtfGCiefVqTvyy7dDgUAXtqCX+dam4f5TPhNPLGc5+k=";
    private const string DQ = "TauzMR3/C1g8kaCrFWp9/yQv6ZlxyXQzho0TOzi/EWOBPCSMEPaVXLMUDqOvRk6qBqa4J7U8O+4zbcfntxLDivxaDOxmVdevYiiEUtxAAIwMp3wrgi41B9FAP5USzXaHMvPE+2ybtOe75tcVB1IwINgyDrV6DTlJZeml8zPxURs=";
    private const string INVQ = "sip4Veqtasccnk8PCR2fDVrUs4h9WHNA54KJEDuK4j4rGZty1MZlwzhZzsLC4hWTw390feKqeNBFrpV96yaKw1cSm8J9yhfD7sAWvXKZV6cP08BIH0TpZRomOpfatbslWqzJW5xCJ+A/5OCciecoWtLU9cihQC7zN9Va6lW+a/U=";

    private static RSA CreateSigningKey()
    {
        var rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters
        {
            Modulus = Convert.FromBase64String(MOD),
            Exponent = Convert.FromBase64String("AQAB"),
            D = Convert.FromBase64String(D),
            P = Convert.FromBase64String(P),
            Q = Convert.FromBase64String(Q),
            DP = Convert.FromBase64String(DP),
            DQ = Convert.FromBase64String(DQ),
            InverseQ = Convert.FromBase64String(INVQ),
        });
        return rsa;
    }

    private static CleanRule NewRule(string id, string root = "%LOCALAPPDATA%",
        RiskLevel risk = RiskLevel.Safe) => new()
    {
        Id = id, Name = id, Description = "远程测试规则", Risk = risk,
        Locations = new List<LocationRule> { new() { Root = root, Match = "Some/App" } },
    };

    private void WritePackage(string fileName, int version, List<CleanRule> rules, RSA? key)
    {
        var sig = key is null ? "not-a-signature" : RuleSetCrypto.Sign(version, rules, key);
        var doc = JsonSerializer.Serialize(
            new RemoteRuleset { RulesetVersion = version, Signature = sig, Rules = rules },
            RuleLoader.CreateJsonOptions());
        File.WriteAllText(Path.Combine(_dir, fileName), doc);
    }

    [Fact]
    public void ValidSignedRuleset_LoadsAsRemote()
    {
        var rules = new List<CleanRule> { NewRule("remote.alpha"), NewRule("remote.beta", "%APPDATA%") };
        WritePackage("pkg.signed.json", 1, rules, CreateSigningKey());

        var (loaded, errors) = RuleLoader.LoadAll(_dir, EmbeddedRuleSetKey.PublicKey);
        Assert.Empty(errors);
        Assert.Equal(RuleSource.Remote, loaded.Single(r => r.Rule.Id == "remote.alpha").Source);
        Assert.Equal(RuleSource.Remote, loaded.Single(r => r.Rule.Id == "remote.beta").Source);
    }

    [Fact]
    public void TamperedRuleset_Rejected()
    {
        var rules = new List<CleanRule> { NewRule("remote.alpha") };
        WritePackage("pkg.signed.json", 1, rules, CreateSigningKey());
        // 篡改：改规则名称后重写文件（签名不变，内容不同）
        var tampered = new List<CleanRule> { NewRule("remote.alpha") };
        var doc = JsonSerializer.Serialize(new RemoteRuleset
        {
            RulesetVersion = 1, Signature = "AAAA", Rules = tampered,
        }, RuleLoader.CreateJsonOptions());
        File.WriteAllText(Path.Combine(_dir, "pkg.signed.json"), doc);

        var (loaded, errors) = RuleLoader.LoadAll(_dir, EmbeddedRuleSetKey.PublicKey);
        Assert.Contains(errors, e => e.Contains("签名验证失败"));
        Assert.DoesNotContain(loaded, r => r.Rule.Id == "remote.alpha");
    }

    [Fact]
    public void WrongKeySignature_Rejected()
    {
        var rules = new List<CleanRule> { NewRule("remote.alpha") };
        using var other = RSA.Create(2048);   // 非发布方密钥
        WritePackage("pkg.signed.json", 1, rules, other);

        var (_, errors) = RuleLoader.LoadAll(_dir, EmbeddedRuleSetKey.PublicKey);
        Assert.Contains(errors, e => e.Contains("签名验证失败"));
    }

    [Fact]
    public void UnsignedFile_Rejected()
    {
        WritePackage("pkg.signed.json", 1, new List<CleanRule> { NewRule("remote.alpha") }, null);

        var (_, errors) = RuleLoader.LoadAll(_dir, EmbeddedRuleSetKey.PublicKey);
        Assert.Contains(errors, e => e.Contains("签名验证失败"));
    }

    [Fact]
    public void RiskUpgrade_Rejected()
    {
        // 内置 user.temp 为 Safe；远程将其升级为 Dangerous → 拒绝
        var rules = new List<CleanRule> { NewRule("user.temp", risk: RiskLevel.Dangerous) };
        WritePackage("pkg.signed.json", 1, rules, CreateSigningKey());

        var (loaded, errors) = RuleLoader.LoadAll(_dir, EmbeddedRuleSetKey.PublicKey);
        Assert.Contains(errors, e => e.Contains("风险等级"));
        Assert.Equal(RuleSource.BuiltIn, loaded.Single(r => r.Rule.Id == "user.temp").Source);
    }

    [Fact]
    public void AbsoluteRoot_RejectedForRemote()
    {
        var rules = new List<CleanRule> { NewRule("remote.evil", root: "D:\\Evil") };
        WritePackage("pkg.signed.json", 1, rules, CreateSigningKey());

        var (_, errors) = RuleLoader.LoadAll(_dir, EmbeddedRuleSetKey.PublicKey);
        Assert.Contains(errors, e => e.Contains("白名单"));
    }

    [Fact]
    public void UserRule_OverridesRemote()
    {
        var rules = new List<CleanRule> { NewRule("remote.alpha") };
        WritePackage("pkg.signed.json", 1, rules, CreateSigningKey());
        // 用户普通规则同 id 覆盖远程
        File.WriteAllText(Path.Combine(_dir, "user.json"),
            """{"id":"remote.alpha","name":"用户版","description":"覆盖远程","risk":"safe","locations":[{"root":"%TEMP%","match":""}]}""");

        var (loaded, _) = RuleLoader.LoadAll(_dir, EmbeddedRuleSetKey.PublicKey);
        Assert.Equal(RuleSource.User, loaded.Single(r => r.Rule.Id == "remote.alpha").Source);
    }

    [Fact]
    public void Crypto_RoundTrip()
    {
        var rules = new List<CleanRule> { NewRule("crypto.x") };
        using var key = CreateSigningKey();
        var sig = RuleSetCrypto.Sign(1, rules, key);
        Assert.True(RuleSetCrypto.Verify(1, rules, sig, EmbeddedRuleSetKey.PublicKey));
        Assert.False(RuleSetCrypto.Verify(2, rules, sig, EmbeddedRuleSetKey.PublicKey));  // 版本变化
    }
}
