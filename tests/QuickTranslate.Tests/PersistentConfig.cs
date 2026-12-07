using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QuickTranslate.Core;

namespace QuickTranslate.Tests;

internal static partial class Program
{
    private static Task ConfigPaths(string dir)
    {
        string app = Directory.CreateDirectory(Path.Combine(dir, "app")).FullName;
        string profile = Path.Combine(dir, "profile");
        string folder = Path.Combine(dir, "dev configs");
        string file = Path.Combine(folder, "custom.JSON");
        ConfigLocation Resolve(string? f, string? d, string? local = null) =>
            ConfigPathResolver.Resolve(app, local ?? profile, f, d);
        void Invalid(string? f, string? d, string variable, string value)
        {
            try { Resolve(f, d); }
            catch (InvalidDataException ex) { Check(ex.Message.Contains(variable) && ex.Message.Contains(value)); return; }
            throw new InvalidOperationException("Accepted an invalid config location.");
        }

        var normal = Resolve(null, "  ");
        Equal(Path.Combine(profile, "QuickTranslate", "config.json"), normal.FilePath);
        string legacy = Path.Combine(app, "config.json");
        Equal(legacy, normal.LegacyPath);
        foreach (string local in new[] { "", "relative-profile" })
        {
            try { Resolve(null, null, local); }
            catch (InvalidDataException ex) { Check(ex.Message.Contains(ConfigPathResolver.DirectoryVariable)); continue; }
            throw new InvalidOperationException("Expected missing profile guidance.");
        }
        string marker = Path.Combine(app, ".portable");
        Directory.CreateDirectory(marker);
        Equal(normal, Resolve(null, null));
        Directory.Delete(marker);
        File.WriteAllText(marker, "");
        File.WriteAllText(legacy, """{"model":"portable"}""");
        var portable = Resolve(null, null, "");
        Equal(new ConfigLocation(legacy), portable);
        Equal("portable", new ConfigService(portable).Load().Model);
        var byDir = Resolve("  ", folder, "");
        Equal(Path.Combine(folder, "config.json"), byDir.FilePath);
        Equal(null, byDir.LegacyPath);
        var byFile = Resolve(file, "ignored-relative-directory", "");
        Equal(file, byFile.FilePath);
        Equal(null, byFile.LegacyPath);
        Equal(new AppConfig(), new ConfigService(byFile).Load());
        Check(!File.Exists(normal.FilePath));
        Invalid("relative.json", folder, ConfigPathResolver.FileVariable, "relative.json");
        Invalid(@"C:relative.json", folder, ConfigPathResolver.FileVariable, @"C:relative.json");
        Invalid(Path.ChangeExtension(file, ".txt"), folder, ConfigPathResolver.FileVariable, ".txt");
        string wrong = Path.Combine(dir, "missing", "bad*.json");
        Invalid(wrong, folder, ConfigPathResolver.FileVariable, wrong);
        wrong = Path.Combine(dir, "NUL.json");
        Invalid(wrong, folder, ConfigPathResolver.FileVariable, wrong);
        string namedDir = Directory.CreateDirectory(Path.Combine(dir, "folder.json")).FullName;
        Invalid(namedDir, null, ConfigPathResolver.FileVariable, namedDir);
        Invalid(null, "relative", ConfigPathResolver.DirectoryVariable, "relative");
        Invalid(null, file, ConfigPathResolver.DirectoryVariable, file);
        string? previousFile = Environment.GetEnvironmentVariable(ConfigPathResolver.FileVariable);
        string? previousDir = Environment.GetEnvironmentVariable(ConfigPathResolver.DirectoryVariable);
        try
        {
            Environment.SetEnvironmentVariable(ConfigPathResolver.FileVariable, file);
            Environment.SetEnvironmentVariable(ConfigPathResolver.DirectoryVariable, folder);
            Equal(byFile, ConfigPathResolver.Resolve());
            Environment.SetEnvironmentVariable(ConfigPathResolver.FileVariable, null);
            Equal(byDir, ConfigPathResolver.Resolve());
        }
        finally
        {
            Environment.SetEnvironmentVariable(ConfigPathResolver.FileVariable, previousFile);
            Environment.SetEnvironmentVariable(ConfigPathResolver.DirectoryVariable, previousDir);
        }
        return Task.CompletedTask;
    }

    private static ConfigLocation ProfileLocation(string dir) => ConfigPathResolver.Resolve(
        Directory.CreateDirectory(Path.Combine(dir, "app")).FullName, Path.Combine(dir, "profile"), null, null);

    private static Task LegacyImport(string dir)
    {
        var location = ProfileLocation(dir);
        string legacy = location.LegacyPath!;
        var store = new ConfigService(location);
        string json = " { \"model\" : \"deepseek-chat\", \"extension\": \"原文\" }\r\n";
        foreach (Encoding encoding in new Encoding[] { new UTF8Encoding(true), Encoding.Unicode })
        {
            File.WriteAllText(legacy, json, encoding);
            byte[] original = File.ReadAllBytes(legacy);
            Equal(AppConfig.DefaultModel, store.Load().Model);
            Check(original.SequenceEqual(File.ReadAllBytes(store.FilePath)));
            Check(original.SequenceEqual(File.ReadAllBytes(legacy)));
            File.Delete(store.FilePath);
        }

        string ciphertext = SecretProtector.Protect("fixture-import");
        string keyFile = Path.Combine(Path.GetDirectoryName(legacy)!, ".env.local");
        foreach (bool keyExists in new[] { false, true })
        {
            if (keyExists) File.WriteAllText(keyFile, "DEEPSEEK_API_KEY=fixture-legacy");
            var source = new JsonObject { ["EnvFilePATH"] = ".env.local", ["model"] = "deepseek-chat",
                ["apiKeyProtected"] = ciphertext, ["futureSetting"] = new JsonArray(5, "value") };
            File.WriteAllText(legacy, source.ToJsonString());
            var loaded = store.Load();
            Equal(keyFile, loaded.EnvFilePath);
            Equal(ciphertext, loaded.ApiKeyProtected);
            Equal(source.ToJsonString(), File.ReadAllText(legacy));
            Equal(keyExists, File.Exists(keyFile));
            if (keyExists) Equal("DEEPSEEK_API_KEY=fixture-legacy", File.ReadAllText(keyFile));
            var saved = JsonNode.Parse(File.ReadAllText(store.FilePath))!;
            Equal(keyFile, (string?)saved["EnvFilePATH"]);
            Equal("deepseek-chat", (string?)saved["model"]);
            Check(JsonNode.DeepEquals(source["futureSetting"], saved["futureSetting"]));
            Equal(loaded, store.Load());
            File.Delete(store.FilePath);
        }
        return Task.CompletedTask;
    }

    private static async Task ConfigRecovery(string dir)
    {
        var location = ProfileLocation(dir);
        string legacy = location.LegacyPath!;
        var store = new ConfigService(location);
        foreach (string damaged in new[] { "{", """{"temperature":-1}""" })
        {
            File.WriteAllText(legacy, damaged);
            if (damaged == "{") await Reject<JsonException>(() => Sync(() => store.Load()));
            else await Reject<InvalidDataException>(() => Sync(() => store.Load()));
            Equal(legacy, store.PathToOpen);
            Check(!File.Exists(store.FilePath));
            store.Save(new AppConfig { Model = "repaired" });
            Equal(store.FilePath, store.PathToOpen);
            Equal("repaired", store.Load().Model);
            Equal(damaged, File.ReadAllText(legacy));
            File.Delete(store.FilePath);
        }

        File.WriteAllText(legacy, """{"model":"original"}""");
        using (File.Open(legacy, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Reject<IOException>(() => Sync(() => store.Load()));
            Equal(legacy, store.PathToOpen);
            Check(!File.Exists(store.FilePath));
        }
        Equal("original", store.Load().Model);
        byte[] good = File.ReadAllBytes(store.FilePath);
        using (File.Open(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try
            {
                store.Save(new AppConfig { Model = "blocked" });
                throw new InvalidOperationException("Replaced a file held without delete sharing.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Check(good.SequenceEqual(File.ReadAllBytes(store.FilePath)));
        Check(!Directory.EnumerateFiles(store.DirectoryPath, "*.tmp").Any());
        File.WriteAllText(store.FilePath, "{");
        await Reject<JsonException>(() => Sync(() => store.Load()));
        Equal(store.FilePath, store.PathToOpen);
        Equal("{", File.ReadAllText(store.FilePath));
        store.Save(new AppConfig());
        Equal(new AppConfig(), store.Load());

        string blocker = Path.Combine(dir, "blocked-directory");
        var retry = new ConfigService(new ConfigLocation(Path.Combine(blocker, "profile", "config.json"), legacy));
        File.WriteAllText(blocker, "fixture");
        await Reject<IOException>(() => Sync(() => retry.Load()));
        Equal("""{"model":"original"}""", File.ReadAllText(legacy));
        Check(!File.Exists(retry.FilePath));
        File.Delete(blocker);
        Equal("original", retry.Load().Model);
    }

    private static async Task ConcurrentConfigCreation(string dir)
    {
        const int count = 8;
        string target = Path.Combine(dir, "new", "nested", "config.json");
        using var start = new Barrier(count);
        var tasks = Enumerable.Range(0, count).Select(i =>
        {
            string legacy = Path.Combine(dir, $"legacy-{i}.json");
            File.WriteAllText(legacy, new JsonObject { ["model"] = $"model-{i}" }.ToJsonString());
            var store = new ConfigService(new ConfigLocation(target, i == 0 ? null : legacy));
            return Task.Factory.StartNew(() =>
            {
                if (!start.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                return store.Load();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }).ToArray();
        var results = await Task.WhenAll(tasks);
        var winner = new ConfigService(target).Load();
        Check(results.All(result => result == winner));
        Equal(1, Directory.EnumerateFiles(Path.GetDirectoryName(target)!).Count());
    }

    private static async Task ConfigVersions(string dir)
    {
        var location = ProfileLocation(dir);
        var store = new ConfigService(location);
        Equal(new AppConfig(), store.Load());
        using (var defaults = JsonDocument.Parse(File.ReadAllText(store.FilePath)))
            Equal(1, defaults.RootElement.GetProperty("configVersion").GetInt32());
        File.WriteAllText(store.FilePath, """{"MoDeL":"old","extension":{"enabled":true},"unknownNull":null}""");
        var loaded = store.Load();
        Equal(new AppConfig { Model = "old" }, loaded);
        var before = JsonNode.Parse(File.ReadAllText(store.FilePath))!;
        before["extraArray"] = new JsonArray(1, "two");
        File.WriteAllText(store.FilePath, before.ToJsonString());
        store.Save(loaded with { Model = "edited" });
        var saved = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        Equal("edited", (string?)saved["model"]);
        Check(!saved.ContainsKey("MoDeL") && saved.ContainsKey("unknownNull") && saved["unknownNull"] == null);
        Check(JsonNode.DeepEquals(before["extension"], saved["extension"]));
        Check(JsonNode.DeepEquals(before["extraArray"], saved["extraArray"]));
        Equal(loaded with { Model = "edited" }, new ConfigService(store.FilePath).Load());
        foreach (string version in new[] { "0", "-1", "1.5", "\"1\"", "null" })
        {
            string json = "{\"configVersion\":" + version + "}";
            File.WriteAllText(store.FilePath, json);
            try { store.Load(); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            { Equal(json, File.ReadAllText(store.FilePath)); continue; }
            throw new InvalidOperationException("Accepted an invalid configVersion.");
        }
        foreach (string source in new[] { store.FilePath, location.LegacyPath! })
        {
            File.Delete(store.FilePath);
            const string newer = """{"model":{"newFormat":true},"ConfigVersion":2}""";
            File.WriteAllText(source, newer);
            await Reject<ConfigUpgradeRequiredException>(() => Sync(() => store.Load()), AppConfig.UpgradeMessage);
            Equal(source, store.PathToOpen);
            await Reject<ConfigUpgradeRequiredException>(() => Sync(() => new ConfigService(location).Save(new AppConfig())));
            Equal(newer, File.ReadAllText(source));
            Equal(source == store.FilePath, File.Exists(store.FilePath));
        }
    }
}
