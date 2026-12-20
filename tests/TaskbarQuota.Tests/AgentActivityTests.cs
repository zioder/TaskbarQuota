using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using TaskbarQuota.AgentActivity;
using TaskbarQuota.Usage;
using Xunit;

namespace TaskbarQuota.Tests;

public sealed class AgentActivityTests
{
    [Fact]
    public void PrimaryPrefersLiveAgentOverNewerCompletedItem()
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = new AgentActivitySnapshot(new[]
        {
            new AgentActivityItem("done", ProviderId.Claude, "Auth", "Finished", AgentActivityStatus.Completed, now.AddMinutes(-2), now),
            new AgentActivityItem("live", ProviderId.Codex, "Tests", "Running tests", AgentActivityStatus.Working, now.AddMinutes(-1), now.AddSeconds(-1)),
        });

        Assert.Equal("live", snapshot.Primary?.Id);
        Assert.True(snapshot.HasUnreadCompletions);
    }

    [Fact]
    public void WaitingAgentIsLiveButFailureIsNot()
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = new AgentActivitySnapshot(new[]
        {
            new AgentActivityItem("waiting", ProviderId.Cursor, "Review", "Waiting for approval", AgentActivityStatus.Waiting, now, now),
            new AgentActivityItem("failed", ProviderId.Cline, "Build", "Build failed", AgentActivityStatus.Failed, now, now),
        });

        Assert.True(snapshot.HasLiveItems);
        Assert.Equal("waiting", snapshot.Primary?.Id);
    }

    [Fact]
    public void CompactItems_ExpiresCompletedButRetainsFailureLonger()
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = new AgentActivitySnapshot(new[]
        {
            new AgentActivityItem("old-done", ProviderId.Claude, "Done", "Finished", AgentActivityStatus.Completed,
                now.AddMinutes(-2), now.AddMinutes(-2)),
            new AgentActivityItem("recent-failed", ProviderId.Cline, "Build", "Failed", AgentActivityStatus.Failed,
                now.AddMinutes(-2), now.AddMinutes(-2)),
        });

        Assert.DoesNotContain(snapshot.CompactItems, item => item.Id == "old-done");
        Assert.Contains(snapshot.CompactItems, item => item.Id == "recent-failed");
        Assert.Contains(snapshot.Items, item => item.Id == "old-done");
    }

    [Fact]
    public void CompactItems_KeepsLiveAgentsRegardlessOfAge()
    {
        var now = DateTimeOffset.UtcNow.AddDays(-2);
        var snapshot = new AgentActivitySnapshot(new[]
        {
            new AgentActivityItem("live", ProviderId.Codex, "Tests", "Working", AgentActivityStatus.Working,
                now, now),
        });

        Assert.Contains(snapshot.CompactItems, item => item.Id == "live");
        Assert.Equal("live", snapshot.Primary?.Id);
    }

    [Fact]
    public void CompactItems_KeepsProcessBackedIdleAgentsRegardlessOfTranscriptAge()
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = new AgentActivitySnapshot(new[]
        {
            new AgentActivityItem("recent-idle", ProviderId.Codex, "Task", "Waiting for the next prompt",
                AgentActivityStatus.Idle, now.AddSeconds(-30), now.AddSeconds(-30)),
            new AgentActivityItem("completed-idle", ProviderId.Codex, "Completed task", "Waiting for the next prompt",
                AgentActivityStatus.Idle, now.AddSeconds(-100), now.AddSeconds(-100)),
            new AgentActivityItem("old-idle", ProviderId.Codex, "Old task", "Waiting for the next prompt",
                AgentActivityStatus.Idle, now.AddSeconds(-130), now.AddSeconds(-130)),
        });

        Assert.Equal(3, snapshot.CompactItems.Count);
        Assert.All(snapshot.CompactItems, item => Assert.Equal(AgentActivityStatus.Idle, item.Status));
        Assert.Equal("recent-idle", snapshot.Primary?.Id);
    }

    [Theory]
    [InlineData("OpenCode Beta", ProviderId.OpenCode)]
    [InlineData("opencode", ProviderId.OpenCode)]
    [InlineData("opencode-beta", ProviderId.OpenCode)]
    [InlineData("OpenCode Dev", ProviderId.OpenCode)]
    [InlineData("opencode-dev", ProviderId.OpenCode)]
    [InlineData("opencode-desktop", ProviderId.OpenCode)]
    [InlineData("opencode-desktop-beta", ProviderId.OpenCode)]
    [InlineData("opencode-desktop-dev", ProviderId.OpenCode)]
    public void DesktopOpenCodeProcess_IsRecognizedAsLiveProvider(string processName, ProviderId expected)
        => Assert.Equal(expected, AgentActivityScanner.DetectDesktopProviderForTesting(processName));

    [Theory]
    [InlineData("code")]
    [InlineData("code-insiders")]
    public void DesktopVsCodeProcess_IsRecognizedAsCopilot(string processName)
        => Assert.Equal(ProviderId.Copilot, AgentActivityScanner.DetectDesktopProviderForTesting(processName));

    [Theory]
    [InlineData("ChatGPT")]
    [InlineData("chatgpt")]
    [InlineData("Codex")]
    public void CodexDesktopProcesses_MapToCodexButAreRecencyGated(string processName)
    {
        Assert.Equal(ProviderId.Codex, AgentActivityScanner.DetectDesktopProviderForTesting(processName));
        Assert.True(AgentActivityScanner.IsRecencyGatedDesktopHostForTesting(processName));
    }

    [Fact]
    public void CodexAppServer_IsRecencyGatedButInteractiveCodexIsNot()
    {
        const string appServer = @"C:\Users\me\AppData\Local\OpenAI\Codex\bin\abc\codex.exe -c features.x=true app-server --analytics-default-enabled";

        Assert.Equal(ProviderId.Codex, AgentActivityScanner.DetectTerminalProviderForTesting("codex", appServer));
        Assert.True(AgentActivityScanner.IsRecencyGatedTerminalCommandForTesting("codex", appServer));
        Assert.True(AgentActivityScanner.IsRecencyGatedTerminalCommandForTesting(
            "node", @"node C:\npm\node_modules\@openai\codex\bin\codex.js app-server"));
        Assert.False(AgentActivityScanner.IsRecencyGatedTerminalCommandForTesting("codex", "codex --model gpt-5"));
        Assert.False(AgentActivityScanner.IsRecencyGatedTerminalCommandForTesting("codex", @"codex ""fix the app-server tests"""));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void CodexWithUnreadableCommandLine_StaysRecencyGated(string commandLine)
    {
        Assert.Equal(ProviderId.Codex, AgentActivityScanner.DetectTerminalProviderForTesting("codex", commandLine));
        Assert.True(AgentActivityScanner.IsRecencyGatedTerminalCommandForTesting("codex", commandLine));
    }

    [Fact]
    public void CodexAppServer_QuotedOptionValueWithSpacesIsOneToken()
    {
        Assert.True(AgentActivityScanner.IsRecencyGatedTerminalCommandForTesting(
            "codex", @"""C:\Program Files\Codex\codex.exe"" -C ""C:\My Projects\repo"" app-server"));
        Assert.False(AgentActivityScanner.IsRecencyGatedTerminalCommandForTesting(
            "codex", @"codex -C ""C:\My Projects\repo"" ""explain app-server"""));
    }

    [Fact]
    public void RecencyGatedHost_DoesNotClaimStaleSession()
    {
        var now = DateTimeOffset.Now;
        var live = new Dictionary<ProviderId, int> { [ProviderId.Codex] = 1 };
        var gated = new HashSet<ProviderId> { ProviderId.Codex };

        Assert.False(AgentActivityScanner.ShouldClaimLive(
            ProviderId.Codex, now.AddDays(-14), 0, live, gated, now));
        Assert.True(AgentActivityScanner.ShouldClaimLive(
            ProviderId.Codex, now.AddMinutes(-10), 0, live, gated, now));
    }

    [Fact]
    public void UngatedHost_StillClaimsQuietSession()
    {
        var now = DateTimeOffset.Now;
        var live = new Dictionary<ProviderId, int> { [ProviderId.Codex] = 1 };

        Assert.True(AgentActivityScanner.ShouldClaimLive(
            ProviderId.Codex, now.AddDays(-14), 0, live, new HashSet<ProviderId>(), now));
        Assert.False(AgentActivityScanner.ShouldClaimLive(
            ProviderId.Codex, now, 1, live, new HashSet<ProviderId>(), now));
    }

    [Fact]
    public void ResolveLiveProviders_OnlyInteractiveTerminalCodexLiftsRecencyGate()
    {
        var desktop = new Dictionary<ProviderId, int> { [ProviderId.Codex] = 1 };
        var gatedDesktop = new HashSet<ProviderId> { ProviderId.Codex };
        var terminal = new Dictionary<ProviderId, int> { [ProviderId.Codex] = 2 };

        var (_, gatedAlone) = AgentActivityScanner.ResolveLiveProviders(
            desktop, gatedDesktop, new Dictionary<ProviderId, int>(), new HashSet<ProviderId>(), _ => false);
        var (_, gatedAppServer) = AgentActivityScanner.ResolveLiveProviders(
            desktop, gatedDesktop, new Dictionary<ProviderId, int> { [ProviderId.Codex] = 1 },
            new HashSet<ProviderId> { ProviderId.Codex }, _ => false);
        var (live, gatedWithCli) = AgentActivityScanner.ResolveLiveProviders(
            desktop, gatedDesktop, terminal, new HashSet<ProviderId>(), _ => false);

        Assert.Contains(ProviderId.Codex, gatedAlone);
        Assert.Contains(ProviderId.Codex, gatedAppServer);
        Assert.DoesNotContain(ProviderId.Codex, gatedWithCli);
        Assert.Equal(2, live[ProviderId.Codex]);
    }

    [Fact]
    public void ResolveLiveProviders_DropsDisabledProviders()
    {
        var desktop = new Dictionary<ProviderId, int> { [ProviderId.Codex] = 1, [ProviderId.Claude] = 1 };
        var terminal = new Dictionary<ProviderId, int> { [ProviderId.Codex] = 1 };

        var (live, gated) = AgentActivityScanner.ResolveLiveProviders(
            desktop, new HashSet<ProviderId> { ProviderId.Codex }, terminal,
            new HashSet<ProviderId> { ProviderId.Codex }, id => id == ProviderId.Codex);

        Assert.False(live.ContainsKey(ProviderId.Codex));
        Assert.True(live.ContainsKey(ProviderId.Claude));
        Assert.Empty(gated);
    }

    [Fact]
    public void RecentOnlyAccumulator_SkipsStaleLatestFallback()
    {
        var stale = DateTime.UtcNow.AddDays(-14);
        var gatedOutput = new List<(ProviderId, string, DateTimeOffset)>();
        var ungatedOutput = new List<(ProviderId, string, DateTimeOffset)>();

        var gated = new AgentActivityScanner.ProcessBackedCandidateAccumulator(gatedOutput, recentOnly: true);
        gated.Add(ProviderId.Codex, "old.jsonl", stale);
        gated.Complete();
        var ungated = new AgentActivityScanner.ProcessBackedCandidateAccumulator(ungatedOutput);
        ungated.Add(ProviderId.Codex, "old.jsonl", stale);
        ungated.Complete();

        Assert.Empty(gatedOutput);
        Assert.Single(ungatedOutput);
    }

    [Fact]
    public void CopilotJsonSession_ExtractsPromptModelAndCompletedState()
    {
        var path = Path.Combine(Path.GetTempPath(), "taskbarquota-copilot-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """
                {"v":{"sessionId":"copilot-json-1","customTitle":"Project SEO Evaluation","selectedModel":{"family":"GPT-4.1"},"requests":[{"message":{"text":"Fix the build"},"response":[{"value":"Done"}]}]}}
                """);

            var item = Assert.Single(AgentActivityScanner.ReadCopilotForTesting(path, claimLive: true));
            Assert.Equal(ProviderId.Copilot, item.Provider);
            Assert.Equal("Project SEO Evaluation", item.Title);
            Assert.Equal("GPT-4.1", item.Model);
            Assert.Equal(AgentActivityStatus.Idle, item.Status);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void CopilotCompletedSession_DoesNotStayLiveJustBecauseVsCodeIsOpen()
    {
        var path = Path.Combine(Path.GetTempPath(), "taskbarquota-copilot-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """
                {"v":{"sessionId":"copilot-old","requests":[{"message":{"text":"Old request"},"response":[{"value":"Done"}]}]}}
                """);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));

            var item = Assert.Single(AgentActivityScanner.ReadCopilotForTesting(path, claimLive: true));

            Assert.Equal(AgentActivityStatus.Completed, item.Status);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void CopilotJsonSession_EmptyResponseRemainsWorking()
    {
        var path = Path.Combine(Path.GetTempPath(), "taskbarquota-copilot-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """
                {"sessionId":"copilot-in-progress","customTitle":"Project SEO Evaluation","requests":[{"message":{"text":"Evaluate the SEO project"},"response":[]}]}
                """);

            var item = Assert.Single(AgentActivityScanner.ReadCopilotForTesting(path, claimLive: true));
            Assert.Equal("Project SEO Evaluation", item.Title);
            Assert.Equal(AgentActivityStatus.Working, item.Status);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void CopilotJsonlSnapshotAndDeltas_UseCustomTitleAndModelState()
    {
        var path = Path.Combine(Path.GetTempPath(), "taskbarquota-copilot-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            File.WriteAllText(path, """
                {"kind":0,"v":{"sessionId":"copilot-snapshot-1","customTitle":"Project SEO Evaluation","requests":[{"message":{"text":"Evaluate SEO"},"modelId":"copilot/auto","modelState":{"value":0},"response":[{"kind":"thinking","value":"Working"}]}]}}
                {"kind":1,"k":["requests",0,"modelState"],"v":{"value":0}}
                """);

            var item = Assert.Single(AgentActivityScanner.ReadCopilotForTesting(path, claimLive: true));
            Assert.Equal("Project SEO Evaluation", item.Title);
            Assert.Equal("copilot/auto", item.Model);
            Assert.Equal(AgentActivityStatus.Working, item.Status);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void CopilotJsonlSession_ReportsWorkingOnlyWhenVsCodeIsLive()
    {
        var path = Path.Combine(Path.GetTempPath(), "taskbarquota-copilot-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            File.WriteAllText(path, """
                {"type":"session.start","data":{"sessionId":"copilot-jsonl-1","startTime":"2026-08-03T12:00:00Z"}}
                {"type":"user.message","data":{"content":"Inspect the failing test"}}
                """);

            var live = Assert.Single(AgentActivityScanner.ReadCopilotForTesting(path, claimLive: true));
            Assert.Equal("Inspect the failing test", live.Title);
            Assert.Equal(AgentActivityStatus.Working, live.Status);

            var closed = Assert.Single(AgentActivityScanner.ReadCopilotForTesting(path, claimLive: false));
            Assert.Equal(AgentActivityStatus.Completed, closed.Status);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void CopilotJsonlSession_ReportsToolActivityAndInsidersHost()
    {
        var root = Path.Combine(Path.GetTempPath(), "Code - Insiders", "User", "workspaceStorage", Guid.NewGuid().ToString("N"), "chatSessions");
        var path = Path.Combine(root, "copilot-tool.jsonl");
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(path, """
                {"type":"user.message","data":{"content":"Run the tests"}}
                {"type":"assistant.message","data":{"toolRequests":[{"name":"shell"}],"status":"running"}}
                """);

            var item = Assert.Single(AgentActivityScanner.ReadCopilotForTesting(path, claimLive: true));
            Assert.Equal("Running shell", item.Step);
            Assert.Equal("VS Code Insiders", item.Host);
            Assert.Equal(AgentActivityStatus.Working, item.Status);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ZcodeDatabase_ExtractsPromptToolAndModel()
    {
        var path = Path.Combine(Path.GetTempPath(), "taskbarquota-zcode-" + Guid.NewGuid().ToString("N") + ".sqlite");
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE session (id TEXT PRIMARY KEY, parent_id TEXT, title TEXT, time_created INTEGER, time_updated INTEGER);
                    CREATE TABLE session_target (session_id TEXT PRIMARY KEY, status TEXT);
                    CREATE TABLE message (id TEXT PRIMARY KEY, session_id TEXT, time_created INTEGER, time_updated INTEGER, data TEXT);
                    CREATE TABLE part (id TEXT PRIMARY KEY, message_id TEXT, session_id TEXT, time_created INTEGER, time_updated INTEGER, data TEXT);
                    INSERT INTO session VALUES ('s1', NULL, 'Review the build', $now, $now);
                    INSERT INTO session_target VALUES ('s1', 'active');
                    INSERT INTO message VALUES ('m1', 's1', $now, $now, '{"role":"user","content":[{"type":"text","text":"Review the build"}]}');
                    INSERT INTO message VALUES ('m2', 's1', $now, $now, '{"role":"assistant","modelID":"GLM-5.2"}');
                    INSERT INTO part VALUES ('p1', 'm2', 's1', $now, $now, '{"type":"tool","tool":"shell","state":{"status":"running","input":{"command":"dotnet test"}}}');
                    """;
                command.Parameters.AddWithValue("$now", now);
                command.ExecuteNonQuery();
            }

            var item = Assert.Single(AgentActivityScanner.ReadZcodeForTesting(path));
            Assert.Equal(ProviderId.Zai, item.Provider);
            Assert.Equal("Review the build", item.Title);
            Assert.Equal("Ran tests", item.Step);
            Assert.Equal("GLM-5.2", item.Model);
            Assert.Equal(AgentActivityStatus.Working, item.Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
        }
    }

    [Fact]
    public void ClineSession_ExtractsTitleToolActionAndWorkingState()
    {
        var root = Path.Combine(Path.GetTempPath(), "taskbarquota-cline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var metadataPath = Path.Combine(root, "cline-1.json");
            var messagesPath = Path.Combine(root, "cline-1.messages.json");
            File.WriteAllText(metadataPath, $$"""
                {
                  "session_id": "cline-1",
                  "started_at": "{{now:O}}",
                  "status": "running",
                  "model": "cline/kimi-k3",
                  "prompt": "<user_input mode=\"act\">Run the build checks</user_input>",
                  "metadata": { "title": "Run the build checks" }
                }
                """);
            File.WriteAllText(messagesPath, $$"""
                {
                  "messages": [
                    { "role": "user", "content": [{ "type": "text", "text": "Run the build checks" }], "ts": {{now.ToUnixTimeMilliseconds()}} },
                    { "role": "assistant", "content": [{ "type": "thinking", "thinking": "Checking the project" }], "ts": {{now.ToUnixTimeMilliseconds()}} },
                    { "role": "assistant", "content": [{ "type": "tool_use", "name": "shell_command", "input": { "command": "dotnet test" } }], "ts": {{now.ToUnixTimeMilliseconds()}} }
                  ]
                }
                """);

            var item = AgentActivityScanner.ReadClineForTesting(metadataPath);

            Assert.NotNull(item);
            Assert.Equal(ProviderId.Cline, item.Provider);
            Assert.Equal("Run the build checks", item.Title);
            Assert.Equal("Ran tests", item.Step);
            Assert.Equal(AgentActivityStatus.Working, item.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ClineSession_OlderThanHistoryWindow_RemainsIdleWhileProcessIsLive()
    {
        var root = Path.Combine(Path.GetTempPath(), "taskbarquota-cline-old-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var lastActivity = DateTimeOffset.UtcNow.AddHours(-8);
            var metadataPath = Path.Combine(root, "cline-old.json");
            File.WriteAllText(metadataPath, $$"""
                {
                  "session_id": "cline-old",
                  "started_at": "{{lastActivity:O}}",
                  "updated_at": "{{lastActivity:O}}",
                  "status": "running",
                  "prompt": "Continue the long-running task"
                }
                """);
            File.SetLastWriteTimeUtc(metadataPath, lastActivity.UtcDateTime);

            var live = AgentActivityScanner.ReadClineForTesting(metadataPath, claimLive: true);
            var closed = AgentActivityScanner.ReadClineForTesting(metadataPath, claimLive: false);

            Assert.NotNull(live);
            Assert.Equal(AgentActivityStatus.Idle, live.Status);
            Assert.NotNull(closed);
            Assert.Equal(AgentActivityStatus.Completed, closed.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void KimiSession_ExtractsTitleToolActionAndSubagentCount()
    {
        var root = Path.Combine(Path.GetTempPath(), "taskbarquota-kimi-" + Guid.NewGuid().ToString("N"));
        var session = Path.Combine(root, "session_kimi-1");
        var main = Path.Combine(session, "agents", "main");
        Directory.CreateDirectory(main);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var statePath = Path.Combine(session, "state.json");
            File.WriteAllText(statePath, $$"""
                {
                  "createdAt": "{{now:O}}",
                  "updatedAt": "{{now:O}}",
                  "title": "New Session",
                  "agents": {
                    "main": { "type": "main" },
                    "worker": { "type": "subagent" }
                  }
                }
                """);
            File.WriteAllText(Path.Combine(main, "wire.jsonl"), $$"""
                {"type":"user_input","text":"Inspect the build" ,"time":{{now.ToUnixTimeMilliseconds()}}}
                {"type":"tool_call","name":"shell","arguments":{"command":"dotnet test"},"time":{{now.ToUnixTimeMilliseconds()}}}
                """);

            var item = AgentActivityScanner.ReadKimiForTesting(statePath);

            Assert.NotNull(item);
            Assert.Equal(ProviderId.Kimi, item.Provider);
            Assert.Equal("Inspect the build", item.Title);
            Assert.Equal("Ran tests", item.Step);
            Assert.Equal(AgentActivityStatus.Working, item.Status);
            Assert.Equal(1, item.SubagentCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LegacyKimiSession_ExtractsDirectWireLog()
    {
        var root = Path.Combine(Path.GetTempPath(), "taskbarquota-kimi-legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var statePath = Path.Combine(root, "state.json");
            File.WriteAllText(statePath, $$"""
                { "created_at": "{{now:O}}", "title": "Legacy session" }
                """);
            File.WriteAllText(Path.Combine(root, "wire.jsonl"), $$"""
                {"type":"user","text":"Review the legacy session","timestamp":{{now.ToUnixTimeMilliseconds()}}}
                {"type":"tool_call","name":"Read","timestamp":{{now.ToUnixTimeMilliseconds()}}}
                """);

            var item = AgentActivityScanner.ReadKimiForTesting(statePath);

            Assert.NotNull(item);
            Assert.Equal(ProviderId.Kimi, item.Provider);
            Assert.Equal("Legacy session", item.Title);
            Assert.Equal("Inspected files", item.Step);
            Assert.Equal(AgentActivityStatus.Working, item.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ClaudeTranscript_ExtractsPromptModelAndToolAction()
    {
        var transcript = string.Join('\n',
            "{\"type\":\"user\",\"sessionId\":\"claude-thread\",\"timestamp\":\"2026-08-01T12:00:00Z\",\"message\":{\"role\":\"user\",\"content\":\"Refactor the activity scanner and add tests\"}}",
            "{\"type\":\"assistant\",\"sessionId\":\"claude-thread\",\"timestamp\":\"2026-08-01T12:00:02Z\",\"message\":{\"model\":\"claude-sonnet-4\",\"content\":[{\"type\":\"tool_use\",\"name\":\"Edit\",\"input\":{\"file_path\":\"AgentActivityScanner.cs\"}}]}}" );

        var info = AgentActivityScanner.ParseTranscriptForTesting(ProviderId.Claude, transcript);

        Assert.Equal("claude-thread", info.ThreadId);
        Assert.Equal("Refactor the activity scanner and add tests", info.Prompt);
        Assert.Equal("claude-sonnet-4", info.Model);
        Assert.Equal("Edited code", info.Step);
        Assert.Equal(AgentActivityScanner.TranscriptState.Action, info.State);
    }

    [Fact]
    public void ClaudeTranscript_AskUserToolBecomesWaiting()
    {
        var transcript = "{\"type\":\"assistant\",\"sessionId\":\"claude-thread\",\"timestamp\":\"2026-08-01T12:00:02Z\",\"message\":{\"content\":[{\"type\":\"tool_use\",\"name\":\"AskUserQuestion\",\"input\":{}}]}}";

        var info = AgentActivityScanner.ParseTranscriptForTesting(ProviderId.Claude, transcript);

        Assert.Equal("Waiting for input", info.Step);
        Assert.Equal(AgentActivityScanner.TranscriptState.Waiting, info.State);
    }

    [Theory]
    [InlineData("t3code_desktop", "T3 Code")]
    [InlineData("synara", "Synara")]
    public void ClaudeTranscript_ExtractsHost(string originator, string expectedHost)
    {
        var transcript = $"{{\"type\":\"user\",\"originator\":\"{originator}\",\"sessionId\":\"claude-thread\",\"timestamp\":\"2026-08-01T12:00:00Z\",\"message\":{{\"content\":\"Identify the host\"}}}}";

        var info = AgentActivityScanner.ParseTranscriptForTesting(ProviderId.Claude, transcript);

        Assert.Equal(expectedHost, info.Host);
    }

    [Fact]
    public void CodexTranscript_ExtractsPromptAndShellAction()
    {
        var transcript = string.Join('\n',
            "{\"timestamp\":\"2026-08-01T11:59:59Z\",\"payload\":{\"type\":\"session_meta\",\"id\":\"codex-thread\"}}",
            "{\"timestamp\":\"2026-08-01T12:00:00Z\",\"payload\":{\"type\":\"user_message\",\"id\":\"codex-thread\",\"message\":\"Run the tests for the scanner\"}}",
            "{\"timestamp\":\"2026-08-01T12:00:02Z\",\"payload\":{\"type\":\"custom_tool_call\",\"id\":\"tool-1\",\"name\":\"shell_command\",\"arguments\":\"dotnet test\"}}" );

        var info = AgentActivityScanner.ParseTranscriptForTesting(ProviderId.Codex, transcript);

        Assert.Equal("codex-thread", info.ThreadId);
        Assert.Equal("Run the tests for the scanner", info.Prompt);
        Assert.Equal("Ran tests", info.Step);
        Assert.Equal(AgentActivityScanner.TranscriptState.Action, info.State);
    }

    [Fact]
    public void OpenCodeDatabase_ExtractsSessionPromptModelAndRunningTool()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taskbarquota-opencode-{Guid.NewGuid():N}.db");
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE session (id TEXT PRIMARY KEY, parent_id TEXT, title TEXT, model TEXT, time_created INTEGER, time_updated INTEGER);
                    CREATE TABLE message (id TEXT PRIMARY KEY, session_id TEXT, data TEXT, time_created INTEGER, time_updated INTEGER);
                    CREATE TABLE part (id TEXT PRIMARY KEY, message_id TEXT, session_id TEXT, data TEXT, time_created INTEGER, time_updated INTEGER);
                    """;
                command.ExecuteNonQuery();

                command.Parameters.Clear();
                command.CommandText = "INSERT INTO session VALUES ($id, NULL, $title, $model, $created, $updated);";
                command.Parameters.AddWithValue("$id", "ses_1");
                command.Parameters.AddWithValue("$title", "Refactor activity scanner");
                command.Parameters.AddWithValue("$model", "{\"id\":\"gpt-5\",\"providerID\":\"openai\"}");
                command.Parameters.AddWithValue("$created", now - 5_000);
                command.Parameters.AddWithValue("$updated", now);
                command.ExecuteNonQuery();

                command.Parameters.Clear();
                command.CommandText = "INSERT INTO message VALUES ($id, 'ses_1', $data, $created, $updated);";
                command.Parameters.AddWithValue("$id", "msg_user");
                command.Parameters.AddWithValue("$data", $"{{\"role\":\"user\",\"time\":{{\"created\":{now - 2_000}}}}}");
                command.Parameters.AddWithValue("$created", now - 2_000);
                command.Parameters.AddWithValue("$updated", now - 2_000);
                command.ExecuteNonQuery();

                command.Parameters.Clear();
                command.CommandText = "INSERT INTO message VALUES ($id, 'ses_1', $data, $created, $updated);";
                command.Parameters.AddWithValue("$id", "msg_assistant");
                command.Parameters.AddWithValue("$data", $"{{\"role\":\"assistant\",\"time\":{{\"created\":{now - 1_000}}},\"finish\":\"tool-calls\",\"modelID\":\"gpt-5\",\"providerID\":\"openai\"}}");
                command.Parameters.AddWithValue("$created", now - 1_000);
                command.Parameters.AddWithValue("$updated", now - 1_000);
                command.ExecuteNonQuery();

                command.Parameters.Clear();
                command.CommandText = "INSERT INTO part VALUES ($id, 'msg_user', 'ses_1', $data, $created, $updated);";
                command.Parameters.AddWithValue("$id", "part_prompt");
                command.Parameters.AddWithValue("$data", "{\"type\":\"text\",\"text\":\"Run the tests for the scanner\"}");
                command.Parameters.AddWithValue("$created", now - 2_000);
                command.Parameters.AddWithValue("$updated", now - 2_000);
                command.ExecuteNonQuery();

                command.Parameters.Clear();
                command.CommandText = "INSERT INTO part VALUES ($id, 'msg_assistant', 'ses_1', $data, $created, $updated);";
                command.Parameters.AddWithValue("$id", "part_tool");
                command.Parameters.AddWithValue("$data", $"{{\"type\":\"tool\",\"tool\":\"bash\",\"state\":{{\"status\":\"running\",\"input\":{{\"command\":\"dotnet test\"}},\"time\":{{\"start\":{now - 500}}}}}}}");
                command.Parameters.AddWithValue("$created", now - 500);
                command.Parameters.AddWithValue("$updated", now - 500);
                command.ExecuteNonQuery();
            }

            var item = Assert.Single(AgentActivityScanner.ReadOpenCodeForTesting(path));

            Assert.Equal(ProviderId.OpenCode, item.Provider);
            Assert.Equal("Refactor activity scanner", item.Title);
            Assert.Equal("Run the tests for the scanner", item.Detail);
            Assert.Equal("gpt-5", item.Model);
            Assert.Equal("Ran tests", item.Step);
            Assert.Equal(AgentActivityStatus.Working, item.Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void GrokSession_ExtractsPromptModelAndRunningTool()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"taskbarquota-grok-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var now = DateTimeOffset.UtcNow.ToString("O");
            File.WriteAllText(Path.Combine(directory, "summary.json"), $$"""
                {
                  "info": { "id": "grok-session-1", "cwd": "C:\\work" },
                  "session_summary": "",
                  "created_at": "{{now}}",
                  "updated_at": "{{now}}",
                  "current_model_id": "grok-4.5",
                  "agent_name": "grok-build"
                }
                """);
            File.WriteAllText(Path.Combine(directory, "chat_history.jsonl"), $$"""
                {"type":"system","content":"system prompt"}
                {"type":"user","content":[{"type":"text","text":"Refactor Grok activity tracking"}]}
                {"type":"assistant","content":"","tool_calls":[{"id":"call-1","name":"shell_command","arguments":"dotnet test"}]}
                """);
            File.WriteAllText(Path.Combine(directory, "events.jsonl"), $$"""
                {"type":"turn_started","ts":"{{now}}","session_id":"grok-session-1"}
                {"type":"tool_started","ts":"{{now}}","tool_name":"shell_command"}
                """);

            var item = Assert.Single(AgentActivityScanner.ReadGrokForTesting(
                Path.Combine(directory, "summary.json")));

            Assert.Equal(ProviderId.Grok, item.Provider);
            Assert.Equal("grok-session-1", item.ThreadId);
            Assert.Equal("Refactor Grok activity tracking", item.Title);
            Assert.Equal("Refactor Grok activity tracking", item.Detail);
            Assert.Equal("grok-4.5", item.Model);
            Assert.Equal("Running command", item.Step);
            Assert.Equal(AgentActivityStatus.Working, item.Status);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AntigravityMetadata_ExtractsPreviewAndWorkspace()
    {
        var metadata = $$"""
            {
              "conversations": {
                "agy-1": {
                  "summary": {
                    "ID": "agy-1",
                    "Title": "",
                    "Preview": "Refactor Antigravity activity tracking",
                    "WorkspaceURIs": ["file:///c:/work/TaskbarQuota"]
                  }
                }
              }
            }
            """;

        var parsed = AgentActivityScanner.ParseAntigravityMetadataForTesting(metadata, "agy-1");

        Assert.NotNull(parsed);
        Assert.Equal("Refactor Antigravity activity tracking", parsed!.Value.Preview);
        Assert.Equal("C:\\work\\TaskbarQuota", parsed.Value.Workspace);
    }

    [Fact]
    public void AntigravityDatabase_ExtractsPromptModelToolAndSubagent()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taskbarquota-antigravity-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE steps (
                        idx INTEGER PRIMARY KEY,
                        step_type INTEGER NOT NULL DEFAULT 0,
                        status INTEGER NOT NULL DEFAULT 0,
                        has_subtrajectory NUMERIC NOT NULL DEFAULT false,
                        metadata BLOB,
                        error_details BLOB,
                        permissions BLOB,
                        task_details BLOB,
                        render_info BLOB,
                        step_payload BLOB,
                        step_format INTEGER NOT NULL DEFAULT 0
                    );
                    """;
                command.ExecuteNonQuery();

                command.Parameters.Clear();
                command.CommandText = """
                    INSERT INTO steps (idx, step_type, status, has_subtrajectory, step_payload)
                    VALUES (1, 5, 3, 1, $payload);
                    """;
                command.Parameters.AddWithValue("$payload", Encoding.UTF8.GetBytes("""
                    {"prompt":"Refactor Antigravity activity tracking","model":"gemini-3","toolName":"grep_search","toolSummary":"Grep for activation","toolAction":"Searching for activation"}
                    """));
                command.ExecuteNonQuery();
            }

            var item = Assert.Single(AgentActivityScanner.ReadAntigravityForTesting(path));

            Assert.Equal(ProviderId.Antigravity, item.Provider);
            Assert.Equal("Refactor Antigravity activity tracking", item.Title);
            Assert.Equal("Refactor Antigravity activity tracking", item.Detail);
            Assert.Equal("gemini-3", item.Model);
            Assert.Equal("Grep for activation", item.Step);
            Assert.Equal(1, item.SubagentCount);
            Assert.Equal(AgentActivityStatus.Working, item.Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void AntigravityGuiTranscript_ExtractsPromptAndToolAction()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"taskbarquota-antigravity-gui-{Guid.NewGuid():N}",
            ".system_generated", "logs");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "transcript.jsonl");
        try
        {
            var now = DateTimeOffset.UtcNow.ToString("O");
            File.WriteAllText(path, $$$"""
                {"step_index":0,"source":"user","type":"USER_INPUT","status":"SUCCESS","created_at":"{{{now}}}","content":"Refactor Antigravity GUI activity tracking"}
                {"step_index":1,"source":"agent","type":"PLANNER_RESPONSE","status":"SUCCESS","created_at":"{{{now}}}","tool_calls":[{"name":"grep_search","args":{"Query":"activation","toolAction":"Searching for activation","toolSummary":"Grep for activation"}}]}
                {"step_index":2,"source":"tool","type":"GREP_SEARCH","status":"SUCCESS","created_at":"{{{now}}}","content":"matches"}
                {"step_index":3,"source":"system","type":"CHECKPOINT","status":"DONE","created_at":"{{{now}}}","content":"# USER Objective:\nSystem Connectivity Test\n"}
                """);

            var item = Assert.Single(AgentActivityScanner.ReadAntigravityGuiForTesting(path));

            Assert.Equal(ProviderId.Antigravity, item.Provider);
            Assert.Equal("System Connectivity Test", item.Title);
            Assert.Equal("Refactor Antigravity GUI activity tracking", item.Detail);
            Assert.Equal("Inspected files", item.Step);
            Assert.Equal(AgentActivityStatus.Working, item.Status);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path)!))
                Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void ActivityTitle_IsSummarizedFromLatestPrompt()
    {
        var title = AgentActivityScanner.SummarizeTitleForTesting(
            "  # Add Claude parity\n\nPlease parse tool calls, session titles, and state colors consistently.");

        Assert.Equal("Add Claude parity", title);
    }

    [Fact]
    public void IdleAgentRemainsLiveAndHasItsOwnStateText()
    {
        var item = new AgentActivityItem(
            "idle", ProviderId.Claude, "Claude", "Waiting for the next prompt",
            AgentActivityStatus.Idle, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        Assert.True(item.IsLive);
        Assert.Equal("Idle", item.StatusText);
    }

    [Fact]
    public void EnumerateAntigravityGuiTranscripts_FindsStandardAndDirect_SkipsDeepStepsAndScratch()
    {
        var brainRoot = Directory.CreateTempSubdirectory("taskbarquota-brain-").FullName;
        try
        {
            var standardDir = Path.Combine(brainRoot, "conv-standard", ".system_generated", "logs");
            var stepsDecoyDir = Path.Combine(brainRoot, "conv-standard", ".system_generated", "steps", "step-1");
            var scratchDecoyDir = Path.Combine(brainRoot, "conv-standard", "scratch", "sub");
            var directDir = Path.Combine(brainRoot, "conv-direct");
            Directory.CreateDirectory(standardDir);
            Directory.CreateDirectory(stepsDecoyDir);
            Directory.CreateDirectory(scratchDecoyDir);
            Directory.CreateDirectory(directDir);

            var standardTranscript = Path.Combine(standardDir, "transcript.jsonl");
            var directTranscript = Path.Combine(directDir, "transcript.jsonl");
            File.WriteAllText(standardTranscript, "{}\n");
            File.WriteAllText(directTranscript, "{}\n");
            File.WriteAllText(Path.Combine(stepsDecoyDir, "transcript.jsonl"), "{}\n");
            File.WriteAllText(Path.Combine(scratchDecoyDir, "transcript.jsonl"), "{}\n");

            var found = AgentActivityScanner.EnumerateAntigravityGuiTranscripts(brainRoot).ToArray();

            Assert.Equal(2, found.Length);
            Assert.Contains(standardTranscript, found);
            Assert.Contains(directTranscript, found);
        }
        finally
        {
            Directory.Delete(brainRoot, recursive: true);
        }
    }

    [Fact]
    public void AntigravityGuiTranscript_CachesParseUntilFileChangesOrCacheCleared()
    {
        var root = Directory.CreateTempSubdirectory("taskbarquota-ag-cache-").FullName;
        var logsDir = Path.Combine(root, ".system_generated", "logs");
        Directory.CreateDirectory(logsDir);
        var path = Path.Combine(logsDir, "transcript.jsonl");
        try
        {
            var now = DateTimeOffset.UtcNow.ToString("O");
            File.WriteAllText(path, $$$"""
                {"step_index":0,"source":"user","type":"USER_INPUT","status":"SUCCESS","created_at":"{{{now}}}","content":"First prompt"}
                """);

            var scanner = new AgentActivityScanner();
            var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero).ToLocalTime();

            Assert.True(scanner.TryReadAntigravityGuiSessionForCacheTesting(path, modified, claimLive: true, out var first));
            Assert.True(scanner.TryReadAntigravityGuiSessionForCacheTesting(path, modified, claimLive: true, out var second));
            Assert.Equal(1, scanner.AntigravityGuiParseCountForTesting);
            Assert.Equal("First prompt", first.Detail);
            Assert.Equal(first.Detail, second.Detail);

            File.AppendAllText(path, "\n" + $$$"""
                {"step_index":1,"source":"tool","type":"RUN_COMMAND","status":"SUCCESS","created_at":"{{{now}}}","content":"ok"}
                """);
            var updatedModified = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero).ToLocalTime();

            Assert.True(scanner.TryReadAntigravityGuiSessionForCacheTesting(path, updatedModified, claimLive: true, out var third));
            Assert.Equal(2, scanner.AntigravityGuiParseCountForTesting);
            Assert.Equal("Running command", third.Step);

            scanner.ClearCache();
            Assert.True(scanner.TryReadAntigravityGuiSessionForCacheTesting(path, updatedModified, claimLive: true, out _));
            Assert.Equal(3, scanner.AntigravityGuiParseCountForTesting);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AntigravityDbSession_CachesSuccessfulReadsAndRetriesMetadataFailures(bool lockMetadata)
    {
        var root = Directory.CreateTempSubdirectory("taskbarquota-ag-dbcache-").FullName;
        var dbPath = Path.Combine(root, "session-1.db");
        try
        {
            using (var con = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                con.Open();
                using var cmd = con.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE steps (
                        idx INTEGER, step_type INTEGER, status INTEGER, has_subtrajectory INTEGER,
                        metadata BLOB, error_details BLOB, permissions BLOB, task_details BLOB,
                        render_info BLOB, step_payload BLOB
                    );
                    INSERT INTO steps VALUES (0, 1, 1, 0, NULL, NULL, NULL, NULL, NULL, CAST('{"prompt":"Check cache","toolSummary":"Inspecting"}' AS BLOB));
                    """;
                cmd.ExecuteNonQuery();
            }

            string metadataPath = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "cache")).FullName,
                "conversation_metadata.json");
            File.WriteAllText(metadataPath, """{"conversations":{"session-1":{"summary":{"Title":"Recovered title"}}}}""");

            var scanner = new AgentActivityScanner();
            var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(dbPath), TimeSpan.Zero).ToLocalTime();


            if (lockMetadata)
            {
                using var locked = File.Open(metadataPath, FileMode.Open, FileAccess.Read, FileShare.None);
                Assert.True(scanner.TryReadAntigravitySessionForCacheTesting(dbPath, modified, claimLive: true, out var fallback, cliHome: root));
                Assert.NotEqual("Recovered title", fallback.Title);
            }
            Assert.True(scanner.TryReadAntigravitySessionForCacheTesting(dbPath, modified, claimLive: true, out var first, cliHome: root));
            Assert.True(scanner.TryReadAntigravitySessionForCacheTesting(dbPath, modified, claimLive: true, out var second, cliHome: root));
            Assert.Equal(lockMetadata ? 2 : 1, scanner.AntigravityDbParseCountForTesting);
            Assert.Equal("Recovered title", first.Title);
            Assert.Equal("Inspecting", first.Step);
            Assert.Equal(first.Step, second.Step);

            scanner.ClearCache();
            Assert.True(scanner.TryReadAntigravitySessionForCacheTesting(dbPath, modified, claimLive: true, out _, cliHome: root));
            Assert.Equal(lockMetadata ? 3 : 2, scanner.AntigravityDbParseCountForTesting);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }
}
