using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SystemTools.ConfigHandlers;
using SystemTools.Services;
using SystemTools.Shared;

namespace ConfigPersistenceSmoke;

internal static partial class Program
{
    private static void TestLegacyData()
    {
        const string json = """
            {
              "floatingWindowLiquidGlass": {"Nested":[0,2,"配置",null]},
              "aiConversationApprovalButtonGlass":{"radius":5.25},
              "customOptionalFeature":true,
              "floatingWindowButtonRows":[null,["a"]],
              "floatingWindowRowRulesets":[null,{"hidingRules":null}],
              "floatingWindowButtonRulesets":{"x":{"hidingRules":null},"y":null},
              "currentFloatingWindowProfile":null,
              "aiApiKey":"dpapi-current-user:v1:invalid"
            }
            """;
        var data = JsonSerializer.Deserialize<MainConfigData>(json)!;
        Assert(data.CurrentFloatingWindowProfile == "Default" && data.FloatingWindowButtonRows[0].Count == 0 &&
            data.FloatingWindowRowRulesets.All(r => r.HidingRules != null) &&
            data.FloatingWindowButtonRulesets.Values.All(r => r.HidingRules != null), "Null guards failed.");
        Assert(data.IsAiApiKeyUnavailable && data.AiApiKey == "", "Unreadable key did not trigger the warning.");
        data.FloatingWindowOpacity = 80;
        var saved = JsonSerializer.SerializeToNode(data)!;
        var original = JsonNode.Parse(json)!;
        foreach (var key in new[] { "floatingWindowLiquidGlass", "aiConversationApprovalButtonGlass", "customOptionalFeature", "aiApiKey" })
            Assert(JsonNode.DeepEquals(original[key], saved[key]), $"Lost field {key}.");
        data.AiApiKey = "test-replacement";
        Assert(!data.IsAiApiKeyUnavailable && !JsonSerializer.Serialize(data).Contains("test-replacement"),
            "Replacement failed to clear warning or leaked plaintext.");
        var old = ProtectedData.Protect(Encoding.UTF8.GetBytes("test-v1"), null, DataProtectionScope.CurrentUser);
        var v1 = JsonSerializer.Serialize(new { aiApiKey = "dpapi-current-user:v1:" + Convert.ToBase64String(old) });
        Assert(JsonSerializer.Deserialize<MainConfigData>(v1)!.AiApiKey == "test-v1", "Old protected keys unreadable.");
    }

    private static async Task TestRecoveryAsync()
    {
        var dir = CreateTempDir("SaveRecovery");
        var oldMain = GlobalConstants.MainConfig;
        var oldFolder = GlobalConstants.PluginConfigFolder;
        GlobalConstants.PluginConfigFolder = dir;
        try
        {
            var main = Path.Combine(dir, "Main.json");
            var history = Path.Combine(dir, "AiConversations.json");
            using var config = new MainConfigHandler(dir);
            using (var store = new AiConversationStore())
            {
                var c = store.CreateConversation();
                c.Title = "original";
                store.Save();
                var mainBackup = main + ".before";
                File.Move(main, mainBackup);
                File.Move(history, history + ".before");
                Directory.CreateDirectory(main);
                Directory.CreateDirectory(history);
                config.Data.AiModel = "after-retry";
                config.Save();
                c.Title = "after-retry";
                store.Save();
                Directory.Delete(main);
                Directory.Delete(history);
                File.Move(mainBackup, main);
                File.Move(history + ".before", history);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                while (!ReadAllTextShared(main).Contains("after-retry") || !ReadAllTextShared(history).Contains("after-retry"))
                    await Task.Delay(60, timeout.Token);
            }

            var contents = File.ReadAllText(history);
            using (var locked = File.Open(history, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var fallback = new AiConversationStore())
            {
                Assert(fallback.LastLoadError != null, "Missing file lock message.");
                fallback.CreateConversation().Title = "while-locked";
                fallback.Save();
            }
            Assert(File.ReadAllText(history) == contents, "Replaced good history while locked.");
            using (var merged = new AiConversationStore())
            {
                Assert(merged.Conversations.Count == 2 && merged.Conversations.Any(c => c.Title == "while-locked") &&
                    merged.Conversations.Any(c => c.Title == "after-retry"), "History merge failed.");
            }
            Assert(!Directory.EnumerateFiles(dir, "*.recovery-*.json").Any(), "Unnecessary recovery files left.");
            using (var readAgain = new AiConversationStore())
                Assert(readAgain.Conversations.Count == 2, "Duplicated recovered messages.");

            var before = File.ReadAllBytes(main);
            using (var locked = File.Open(main, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var readOnly = new MainConfigHandler(dir))
            {
                Assert(readOnly.IsReadOnly, "Unavailable config not protected.");
                readOnly.Data.AiModel = "transient";
                readOnly.Save();
            }
            Assert(File.ReadAllBytes(main).SequenceEqual(before), "Overwrote locked config.");
            AssertNoTmpFiles(dir);
        }
        finally
        {
            GlobalConstants.MainConfig = oldMain;
            GlobalConstants.PluginConfigFolder = oldFolder;
            CleanupTempDir(dir);
        }
    }
}
