using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using QuickTranslate.Core;

namespace QuickTranslate.Tests;

internal static partial class Program
{
    private static void SecretProtection()
    {
        const string key = "  fixture-密钥-🔑  ";
        string ciphertext = SecretProtector.Protect(key);
        Check(ciphertext.Length > 0 && ciphertext != key);
        Check(SecretProtector.TryUnprotect(ciphertext, out var plaintext));
        Equal(key, plaintext);
        Equal("", SecretProtector.Protect(""));

        byte[] tampered = Convert.FromBase64String(ciphertext);
        tampered[^1] ^= 0x80;
        foreach (string? invalid in new[] { null, "", "  ", "not:base64", "AQIDBA==", Convert.ToBase64String(tampered) })
        {
            Check(!SecretProtector.TryUnprotect(invalid, out plaintext));
            Equal(null, plaintext);
        }
    }

    private static async Task CredentialConfig(string dir)
    {
        var store = new ConfigService(Path.Combine(dir, "config.json"));
        File.WriteAllText(store.FilePath, """{"apiKeySource":"  DiReCt ","apiKeyProtected":"damaged","envFilePath":"fixture.env"}""");
        var config = store.Load();
        Equal("direct", config.ApiKeySource);
        Equal("damaged", config.ApiKeyProtected);
        Equal(null, config.Validate());

        const string key = "fixture-config-key";
        string protectedKey = SecretProtector.Protect(key);
        store.Save(config with { ApiKeySource = " DiRECT ", ApiKeyProtected = protectedKey });
        string saved = File.ReadAllText(store.FilePath);
        Check(!saved.Contains(key, StringComparison.Ordinal));
        using var doc = JsonDocument.Parse(saved);
        Equal("direct", doc.RootElement.GetProperty("apiKeySource").GetString());
        Equal(protectedKey, doc.RootElement.GetProperty("apiKeyProtected").GetString());
        Equal("fixture.env", doc.RootElement.GetProperty("envFilePath").GetString());
        var expected = config with { ApiKeyProtected = protectedKey };
        Equal(expected, store.Load());
        Equal(expected, JsonSerializer.Deserialize(saved, AppJsonContext.Default.AppConfig));

        File.WriteAllText(store.FilePath, """{"apiKeySource":"  EnV  "}""");
        Equal(new AppConfig(), store.Load());
        const string sourceError = "API Key 来源仅支持直接填写或从 .env 文件读取。";
        foreach (var (json, error) in new[]
        {
            ("""{"apiKeySource":"file"}""", sourceError),
            ("""{"apiKeySource":""}""", sourceError),
            ("""{"apiKeySource":null}""", sourceError),
            ("""{"apiKeyProtected":null}""", "API Key 配置无效。")
        })
        {
            File.WriteAllText(store.FilePath, json);
            await Reject<InvalidDataException>(() => Sync(() => store.Load()), error);
            var invalid = JsonSerializer.Deserialize(json, AppJsonContext.Default.AppConfig)!;
            Equal(error, invalid.Validate());
            await Reject<InvalidDataException>(() => Sync(() => store.Save(invalid)), error);
            Equal(json, File.ReadAllText(store.FilePath));
        }
    }

    private static async Task ClientCredentials(string dir)
    {
        var env = Fixture(dir);
        var direct = env with { ApiKeySource = "direct", ApiKeyProtected = SecretProtector.Protect("  fixture-direct  ") };
        var sentKeys = new List<string?>();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Equal("Bearer", request.Headers.Authorization?.Scheme);
            sentKeys.Add(request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Hello + Done) });
        }));
        var client = new DeepSeekClient(http);
        Task<string> Translate(AppConfig config) => Gather(client.TranslateAsync(config, "你好", default));

        Equal("Hello", await Translate(direct));
        Equal("Hello", await Translate(env with { ApiKeyProtected = direct.ApiKeyProtected }));
        const string missing = "未填写 API Key，请打开设置输入 API Key 或切换为 .env 文件读取。";
        const string unreadable = "已保存的 API Key 无法在当前设备解密，请在设置中重新输入。";
        foreach (var (blob, error) in new[]
        {
            ("", missing), ("  ", missing), ("not:base64", unreadable),
            ("AQIDBA==", unreadable), (SecretProtector.Protect("  "), unreadable)
        })
            await Reject<InvalidDataException>(() => Translate(direct with { ApiKeyProtected = blob }), error);

        await Reject<InvalidDataException>(() => Translate(env with
        {
            EnvFilePath = Path.Combine(dir, "missing.env"), ApiKeyProtected = direct.ApiKeyProtected
        }), "未找到 DEEPSEEK_API_KEY，请检查 .env.local 路径。");
        Check(sentKeys.SequenceEqual(["fixture-direct", "fixture-one"]));
    }
}
