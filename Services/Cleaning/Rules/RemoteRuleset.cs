using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DiskAnalyzer.Models.Cleaning;

namespace DiskAnalyzer.Services.Cleaning.Rules;

/// <summary>
/// 带签名的远程规则集（`*.signed.json`）：由可信发布方签名，应用内置公钥验签。
/// 未签名/签名错误/被篡改的规则集一律拒绝加载（fail-closed）。
/// </summary>
public sealed class RemoteRuleset
{
    /// <summary>规则集版本号（用于未来增量更新）。</summary>
    public int RulesetVersion { get; init; }

    /// <summary>base64 编码的 RSA-SHA256 签名（对 version + rules 的确定性 JSON）。</summary>
    public string Signature { get; init; } = "";

    /// <summary>规则列表（每条须通过校验且不得高于内置同名规则的风险等级）。</summary>
    public List<CleanRule> Rules { get; init; } = new();
}

/// <summary>规则集签名/验签工具（RSA-2048, SHA256, PKCS#1）。</summary>
public static class RuleSetCrypto
{
    /// <summary>签名负载：version + 换行 + rules 的确定性紧凑 JSON（签名方与验证方一致）。</summary>
    public static byte[] BuildPayload(int version, IReadOnlyList<CleanRule> rules)
    {
        var json = JsonSerializer.Serialize(rules, RuleLoader.CreateJsonOptions());
        return Encoding.UTF8.GetBytes(version + "\n" + json);
    }

    /// <summary>签名（发布工具 / 测试用）。</summary>
    public static string Sign(int version, IReadOnlyList<CleanRule> rules, RSA privateKey)
        => Convert.ToBase64String(privateKey.SignData(BuildPayload(version, rules),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

    /// <summary>验签；任何异常（坏 base64 / 签名不匹配）都返回 false。</summary>
    public static bool Verify(int version, IReadOnlyList<CleanRule> rules, string signatureBase64, RSA publicKey)
    {
        try
        {
            var sig = Convert.FromBase64String(signatureBase64);
            return publicKey.VerifyData(BuildPayload(version, rules), sig,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch { return false; }
    }

    /// <summary>由 base64 的 Modulus/Exponent 构造公钥（生产内嵌密钥）。</summary>
    public static RSA CreatePublicKey(string modulusB64, string exponentB64 = "AQAB")
    {
        var rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters
        {
            Modulus = Convert.FromBase64String(modulusB64),
            Exponent = Convert.FromBase64String(exponentB64),
        });
        return rsa;
    }
}

/// <summary>应用内置的规则集公钥（验证远程规则集签名；对应私钥仅由发布方持有）。</summary>
internal static class EmbeddedRuleSetKey
{
    public const string ModulusB64 = "2qzYTcg8V4pIWe52Ze8Qu1QBOe76M3tFRWwZjWg+AqAKdlXViL+/ug62iCEe9kbLRjmluyAhMlcdL6pKTNa1odz+Zx3fM9k44kX2RJjvUXwSryDDxZsayeH2sIJ59mlnbXv6e1Ls74QloKp0J5Brl6qAFBbZ0DQcVBx3xT2FREreio4vIBcQvQUmbU4fBWu4VJmMmS5cxYe7LrvwL0jI8HV88bhCSalt6OOVeKguB2TVjp/BOe50ZRjNUH+OyMJ/ehEVsd2KU9+6iQG5elRSgl0JR9+U8ZpnNv9+D5xNckJ46bgu0Va7lvROO3mHfKLXNdaPwYoxA9zU/NNZG7VrsQ==";
    public const string ExponentB64 = "AQAB";

    private static readonly Lazy<RSA> _public =
        new(() => RuleSetCrypto.CreatePublicKey(ModulusB64, ExponentB64));

    public static RSA PublicKey => _public.Value;
}
