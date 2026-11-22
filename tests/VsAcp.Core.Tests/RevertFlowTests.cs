using VsAcp.Core.Abstractions;
using VsAcp.Core.Services;
using VsAcp.Core.Tests.Support;

namespace VsAcp.Core.Tests;

/// <summary>Checkpoint + "Revert to here" end to end: agent edits files, user reverts, conversation is rebuilt.</summary>
public class RevertFlowTests
{
    // An agent that forks its session at a message, as claude-agent-acp does: it advertises session/fork, names itself
    // claude-agent-acp, and every reply carries the agent's message id.
    private static object Scenario() => new { agentCapabilities = CanFork(), agentName = AgentPresets.ClaudeCodeAgentName, turns = Turns() };

    private static object CanFork() => new { loadSession = false, sessionCapabilities = new { fork = new { }, close = new { } } };

    // Without fork: such an agent can only be reverted to the first message, which keeps nothing.
    private static object NoFork() => new { loadSession = false };

    private static object[] Turns() => new object[]
    {
        new
        {
            when = "one",
            steps = new object[]
            {
                new { write = new { path = "a.txt", content = "one" } },
                new { say = "wrote one", messageId = "m-one" }
            }
        },
        new
        {
            when = "two",
            steps = new object[]
            {
                new { write = new { path = "a.txt", content = "two" } },
                new { write = new { path = "new.txt", content = "created by two" } },
                new { say = "wrote two", messageId = "m-two" }
            }
        },
        new { steps = new object[] { new { say = "ok", messageId = "m-ok" } } }
    };

    [Fact]
    public async Task Files_written_by_the_agent_through_the_client_land_in_the_workspace()
    {
        using var h = await ChatHarness.CreateAsync(Scenario());

        await h.SendAsync("one");

        Assert.Equal("one", h.ReadFile("a.txt"));
    }

    [Fact]
    public async Task Revert_restores_files_and_truncates_the_conversation()
    {
        using var h = await ChatHarness.CreateAsync(Scenario());
        h.WriteFile("a.txt", "orig");

        await h.SendAsync("one");
        await h.SendAsync("two");
        Assert.Equal("two", h.ReadFile("a.txt"));
        Assert.True(h.FileExists("new.txt"));

        var reverted = await h.RevertToUserMessageAsync(1);

        Assert.Equal("two", reverted!.Content);
        Assert.Equal("one", h.ReadFile("a.txt"));
        Assert.False(h.FileExists("new.txt"));
        Assert.Equal(new[] { "one", "wrote one" }, h.Messages.Select(m => m.Content).ToArray());

        var persisted = await h.PersistedAsync();
        Assert.Equal(new[] { "one", "wrote one" }, persisted.Select(p => p.Content).ToArray());

        await h.RevertToUserMessageAsync(0);

        Assert.Equal("orig", h.ReadFile("a.txt"));
        Assert.Empty(h.Messages);
    }

    [Fact]
    public async Task Side_effects_made_directly_on_disk_are_reverted_too()
    {
        // Terminal-style changes: the agent edits and deletes files itself, bypassing fs/write_text_file.
        using var h = await ChatHarness.CreateAsync(new
        {
            turns = new[]
            {
                new
                {
                    steps = new object[]
                    {
                        new { disk = new { path = "made.txt", content = "from a shell" } },
                        new { disk = new { path = "keep.txt", content = "changed" } },
                        new { deleteDisk = "gone.txt" },
                        new { say = "done" }
                    }
                }
            }
        });
        h.WriteFile("keep.txt", "original");
        h.WriteFile("gone.txt", "precious");

        await h.SendAsync("shell stuff");
        Assert.True(h.FileExists("made.txt"));
        Assert.False(h.FileExists("gone.txt"));

        await h.RevertToUserMessageAsync(0);

        Assert.False(h.FileExists("made.txt"));
        Assert.Equal("original", h.ReadFile("keep.txt"));
        Assert.Equal("precious", h.ReadFile("gone.txt"));
    }

    // The agent edits a.txt with a tool call that reports the diff, and its command also leaves side.txt behind
    // without saying so.
    private static object ReportedEditScenario() => new
    {
        turns = new[]
        {
            new
            {
                steps = new object[]
                {
                    new { update = new { sessionUpdate = "tool_call", toolCallId = "e", title = "Edit a.txt", kind = "edit", status = "pending" } },
                    new { disk = new { path = "a.txt", content = "agent" } },
                    new { disk = new { path = "side.txt", content = "side effect" } },
                    new { update = new
                    {
                        sessionUpdate = "tool_call_update",
                        toolCallId = "e",
                        status = "completed",
                        content = new[] { new { type = "diff", path = "{cwd}\\a.txt", newText = "agent" } }
                    } },
                    new { say = "done" }
                }
            }
        }
    };

    [Fact]
    public async Task By_default_a_revert_restores_only_the_files_the_agent_reported()
    {
        using var h = await ChatHarness.CreateAsync(ReportedEditScenario());
        h.WriteFile("a.txt", "orig");
        h.WriteFile("mine.txt", "orig");

        await h.SendAsync("edit it");
        h.WriteFile("mine.txt", "my own edit");

        var preview = await h.PreviewRevertAsync(0);
        Assert.True(preview.AgentFilesKnown);
        Assert.Equal(new[] { "a.txt" }, preview.Agent.Modified.ToArray());
        Assert.Equal(1, preview.Agent.TotalCount);
        Assert.Equal(new[] { "mine.txt" }, preview.Other.Modified.ToArray());
        Assert.Equal(new[] { "side.txt" }, preview.Other.Deleted.ToArray());

        await h.RevertToUserMessageAsync(0, includeOther: false);

        Assert.Equal("orig", h.ReadFile("a.txt"));
        Assert.Equal("my own edit", h.ReadFile("mine.txt"));
        Assert.Equal("side effect", h.ReadFile("side.txt"));
        Assert.Empty(h.Messages);
    }

    [Fact]
    public async Task Also_reverting_other_changes_restores_every_file()
    {
        using var h = await ChatHarness.CreateAsync(ReportedEditScenario());
        h.WriteFile("a.txt", "orig");
        h.WriteFile("mine.txt", "orig");

        await h.SendAsync("edit it");
        h.WriteFile("mine.txt", "my own edit");

        await h.RevertToUserMessageAsync(0, includeOther: true);

        Assert.Equal("orig", h.ReadFile("a.txt"));
        Assert.Equal("orig", h.ReadFile("mine.txt"));
        Assert.False(h.FileExists("side.txt"));
    }

    [Fact]
    public async Task The_files_a_step_changed_are_saved_with_it()
    {
        using var h = await ChatHarness.CreateAsync(ReportedEditScenario());
        h.WriteFile("a.txt", "orig");

        await h.SendAsync("edit it");

        var persisted = await h.PersistedAsync();
        Assert.True(Assert.Single(persisted, p => p.ItemType == "User").TracksChangedFiles);
        Assert.Equal(new[] { h.PathOf("a.txt") }, Assert.Single(persisted, p => p.ItemType == "ToolStep").ChangedFiles);
    }

    private static string? ForkPointOf(System.Text.Json.Nodes.JsonObject forkRequest) =>
        (string?)forkRequest["_meta"]?["jetbrains"]?["air"]?["fork"]?["messageId"];

    // Everything a refused revert must leave alone, so the test can check nothing changed.
    private static async Task<(string File, int Persisted, string? AgentSession)> StateOf(ChatHarness h) =>
        (h.ReadFile("a.txt"), (await h.PersistedAsync()).Count, (await h.IndexEntryAsync()).AcpSessionId);

    // A turn that ends on a tool step: "on it", then a tool call, and no reply after it (stopped there, or the agent
    // ended the turn without one). completeTool false: the agent never finished the call either.
    private static object EndsOnAToolStep(bool completeTool) => new
    {
        agentCapabilities = CanFork(),
        agentName = AgentPresets.ClaudeCodeAgentName,
        turns = new object[]
        {
            new { when = "one", steps = new object[]
            {
                new { say = "on it", messageId = "m-one" },
                new { update = new { sessionUpdate = "tool_call", toolCallId = "w", title = "Write a.txt", kind = "edit", status = "pending" } },
                new { write = new { path = "a.txt", content = "one" } },
                completeTool
                    ? new { update = (object)new { sessionUpdate = "tool_call_update", toolCallId = "w", status = "completed" } }
                    : new { update = (object)new { sessionUpdate = "usage_update", used = 1, size = 100 } }
            } },
            new { steps = new object[] { new { say = "ok", messageId = "m-ok" } } }
        }
    };

    [Fact]
    public async Task A_revert_after_a_turn_that_did_not_end_on_a_reply_is_refused_and_changes_nothing()
    {
        // The agent's session cannot be cut there, so no Revert is offered (a fork at "on it" could cut its tool call
        // from the result).
        using var h = await ChatHarness.CreateAsync(EndsOnAToolStep(completeTool: true));
        await h.SendAsync("one");
        await h.SendAsync("two");
        var before = await StateOf(h);

        var refused = await Assert.ThrowsAsync<ForkFailedException>(() => h.RevertToUserMessageAsync(1));

        Assert.Contains("cannot be cut", refused.Message);
        Assert.Empty(h.Received("session/fork"));
        Assert.Equal(before, await StateOf(h));
        Assert.Contains(h.Messages, m => m.Content.Contains("Not reverted") && m.Content.Contains("Nothing was changed"));
    }

    [Fact]
    public async Task A_tool_step_the_agent_never_finished_also_blocks_the_cut()
    {
        // A step is persisted when it completes; one the agent never finished used to be missing from the store, so
        // the revert saw the turn end on "on it" and forked there.
        using var h = await ChatHarness.CreateAsync(EndsOnAToolStep(completeTool: false));
        await h.SendAsync("one");
        await h.SendAsync("two");

        await Assert.ThrowsAsync<ForkFailedException>(() => h.RevertToUserMessageAsync(1));

        Assert.Empty(h.Received("session/fork"));
    }

    [Fact]
    public async Task A_tool_step_the_agent_never_finished_is_closed_with_the_turn_and_saved()
    {
        using var h = await ChatHarness.CreateAsync(EndsOnAToolStep(completeTool: false));
        await h.SendAsync("one");

        var step = Assert.Single(h.Messages, m => m.Type == ChatItemType.ToolStep);
        Assert.Equal(OutputItemStatus.Warning, step.Status);
        Assert.False(step.IsStreaming);
        var saved = Assert.Single(await h.PersistedAsync(), p => p.ItemType == nameof(ChatItemType.ToolStep));
        Assert.Equal("Write a.txt", saved.Title);
        Assert.Equal(nameof(OutputItemStatus.Warning), saved.StatusText);
        // Its outcome is unknown: the file it wrote is not claimed as the agent's (the scan lists it instead).
        Assert.Empty(saved.ChangedFiles!);
    }

    [Theory]
    [InlineData(false, null)]          // Cursor: no session/fork at all
    [InlineData(true, "fake-agent")]   // advertises fork, but nothing says it reads the fork point
    public async Task An_agent_that_cannot_fork_at_a_message_is_only_reverted_to_the_first_message(bool advertisesFork, string? agentName)
    {
        using var h = await ChatHarness.CreateAsync(new { agentCapabilities = advertisesFork ? CanFork() : NoFork(), agentName, turns = Turns() });
        h.WriteFile("a.txt", "orig");
        await h.SendAsync("one");
        await h.SendAsync("two");

        await Assert.ThrowsAsync<ForkFailedException>(() => h.RevertToUserMessageAsync(1));
        Assert.Empty(h.Received("session/fork"));
        Assert.Equal("two", h.ReadFile("a.txt"));

        await h.RevertToUserMessageAsync(0);
        Assert.Equal("orig", h.ReadFile("a.txt"));
        Assert.Empty(h.Messages);
    }

    [Fact]
    public async Task A_revert_retries_a_file_another_program_holds_for_a_moment()
    {
        // 2026-10-28: the workspace scan after a turn (and in VS an indexer or virus scanner) has a file open for
        // reading for a few milliseconds, and the restore's exclusive write threw "a.txt in use", stopping half-way.
        using var h = await ChatHarness.CreateAsync(Scenario());
        await h.SendAsync("one");
        await h.SendAsync("two");

        var held = new FileStream(h.PathOf("a.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
        // A dedicated thread, not Task.Run/Task.Delay: on a starved pool the release would come after the retries gave up.
        new Thread(() => { Thread.Sleep(300); held.Dispose(); }) { IsBackground = true }.Start();
        await h.RevertToUserMessageAsync(1);

        Assert.Equal("one", h.ReadFile("a.txt"));
        Assert.False(h.FileExists("new.txt"));
        Assert.DoesNotContain(h.Messages, m => m.Content.Contains("Not restored"));
        Assert.Equal(new[] { "one", "wrote one" }, h.Messages.Select(m => m.Content).ToArray());
    }

    [Fact]
    public async Task A_file_that_stays_locked_does_not_stop_the_revert_and_is_named_in_a_notice()
    {
        using var h = await ChatHarness.CreateAsync(Scenario());
        await h.SendAsync("one");
        await h.SendAsync("two");

        using (new FileStream(h.PathOf("a.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await h.RevertToUserMessageAsync(1);

        Assert.Equal("two", h.ReadFile("a.txt")); // left as it was
        Assert.False(h.FileExists("new.txt"));    // the rest of the restore was done
        var persisted = await h.PersistedAsync();
        Assert.Equal(new[] { "one", "wrote one" }, persisted.Select(p => p.Content).ToArray()); // and the history cut
        Assert.Contains(h.Messages, m => m.Content.Contains("Not restored") && m.Content.Contains("a.txt"));
    }

    [Fact]
    public async Task A_revert_to_a_checkpoint_this_chat_does_not_own_changes_nothing()
    {
        // 2026-10-25 in VS: a Revert click in one tab also ran in every other open tab. There the checkpoint was
        // no message of the chat, and the revert restored every file and deleted the chat's whole history.
        using var h = await ChatHarness.CreateAsync(Scenario());
        await h.SendAsync("one");
        await h.SendAsync("two");
        var otherChats = await h.Checkpoints.CreateCheckpointAsync(); // as another tab's message would own it
        h.WriteFile("a.txt", "edited after that checkpoint");
        var persisted = await h.PersistedAsync();
        var shown = h.Messages.Count;

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.RevertToCheckpointAsync(otherChats!));

        Assert.Equal("edited after that checkpoint", h.ReadFile("a.txt"));
        Assert.Equal(persisted.Count, (await h.PersistedAsync()).Count);
        Assert.Equal(shown, h.Messages.Count);
        await h.SendAsync("three");
        Assert.Single(h.Received("session/new"));
        Assert.Empty(h.Received("session/fork"));
    }

    // ---- the agent process survives a revert ----

    private static object SupportsClose() => new { loadSession = false, sessionCapabilities = new { close = new { } } };

    [Fact]
    public async Task After_a_revert_the_next_send_opens_a_new_session_on_the_same_agent()
    {
        // A revert used to kill the agent, so the next message paid a cold start (6-15 s with npx).
        using var h = await ChatHarness.CreateAsync(new { agentCapabilities = NoFork(), turns = Turns() });
        await h.SendAsync("one");
        await h.SendAsync("two");
        await h.RevertToUserMessageAsync(0);

        await h.SendAsync("three");

        Assert.Single(h.AgentProcessIds());
        Assert.Single(h.Received("initialize"));
        Assert.Equal(2, h.Received("session/new").Count);
        Assert.Equal("fake-session-2", (string?)h.Received("session/prompt").Last()["sessionId"]);
        Assert.Equal("three", h.PromptTexts().Last());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_revert_closes_the_old_session_when_the_agent_supports_it(bool supportsClose)
    {
        using var h = await ChatHarness.CreateAsync(new
        {
            agentCapabilities = supportsClose ? SupportsClose() : new { loadSession = false },
            turns = Turns()
        });
        await h.SendAsync("one");
        await h.RevertToUserMessageAsync(0);

        await h.SendAsync("again");

        if (supportsClose)
            Assert.Equal("fake-session-1", (string?)Assert.Single(h.Received("session/close"))["sessionId"]);
        else
            Assert.Empty(h.Received("session/close"));
    }

    [Fact]
    public async Task Late_updates_from_the_closed_session_do_not_reach_the_chat()
    {
        using var h = await ChatHarness.CreateAsync(new
        {
            agentCapabilities = SupportsClose(),
            updatesOnClose = new object[]
            {
                new { sessionUpdate = "usage_update", used = 999, size = 1000 },
                new { sessionUpdate = "session_info_update", title = "STALE TITLE" }
            },
            turns = Turns()
        });
        await h.SendAsync("one");
        await h.SendAsync("two");
        await h.RevertToUserMessageAsync(0);
        await h.WaitUntilAsync(() => h.AgentLog().Any(e => (string?)e["dir"] == "out" && e.ToJsonString().Contains("STALE TITLE")),
            "the agent to send its late updates");

        await h.SendAsync("three"); // everything the agent sent before this turn's answers has been handled

        Assert.Null(h.Service.Usage);
        Assert.NotEqual("STALE TITLE", (await h.IndexEntryAsync()).Title);
    }

    [Fact]
    public async Task A_running_agent_that_does_not_open_a_new_session_in_time_is_restarted()
    {
        // The process may look alive while the agent is wedged (a launcher holding the pipes); the old kill on
        // revert recovered that, so the cheap path must give up and restart.
        using var h = await ChatHarness.CreateAsync(new
            {
                answerDelayMs = new Dictionary<string, int> { ["session/new"] = 1500 },
                turns = Turns()
            },
            o => o.NewSessionOnRunningAgentTimeout = TimeSpan.FromMilliseconds(300));
        await h.SendAsync("one");
        await h.SendAsync("two");
        await h.RevertToUserMessageAsync(0);

        var result = await h.SendWithinAsync("three");

        Assert.Equal(TurnResult.Completed, result);
        var pids = h.AgentProcessIds();
        Assert.Equal(2, pids.Count);
        Assert.False(ChatHarness.IsRunning(pids[0]));
        Assert.Equal("three", h.PromptTexts().Last());
    }

    [Fact]
    public async Task Reverting_to_the_first_message_starts_a_new_agent_session_without_a_fork()
    {
        using var h = await ChatHarness.CreateAsync(Scenario());

        await h.SendAsync("one");
        await h.RevertToUserMessageAsync(0);
        Assert.Null((await h.IndexEntryAsync()).AcpSessionId);
        await h.SendAsync("again");

        Assert.Empty(h.Received("session/fork"));
        Assert.Equal(2, h.Received("session/new").Count);
        Assert.Equal("again", h.PromptTexts().Last());
    }

    // ---- the agent's session is forked at the last kept reply ----

    [Fact]
    public async Task A_revert_forks_the_agent_session_at_the_last_kept_reply_when_the_agent_can()
    {
        using var h = await ChatHarness.CreateAsync(Scenario());
        h.WriteFile("a.txt", "orig");
        await h.SendAsync("one");
        await h.SendAsync("two");

        await h.RevertToUserMessageAsync(1);

        var fork = Assert.Single(h.Received("session/fork"));
        Assert.Equal("fake-session-1", (string?)fork["sessionId"]);
        Assert.Equal("m-one", ForkPointOf(fork));
        Assert.Equal("one", h.ReadFile("a.txt"));
        // The fork is a session of its own, saved at once, so a VS restart before the next message loads it.
        Assert.Equal("fake-session-2", (await h.IndexEntryAsync()).AcpSessionId);

        await h.SendAsync("three");

        var prompt = h.Received("session/prompt").Last();
        Assert.Equal("fake-session-2", (string?)prompt["sessionId"]);
        Assert.Equal("three", h.PromptTexts().Last());
        Assert.Single(h.Received("session/new"));
        Assert.Equal("fake-session-1", (string?)Assert.Single(h.Received("session/close"))["sessionId"]);
        Assert.Single(h.AgentProcessIds());
    }

    [Fact]
    public async Task A_forked_session_is_forked_again_by_the_next_revert()
    {
        // The copy keeps the agent's message ids, so a revert in it finds its fork point there.
        using var h = await ChatHarness.CreateAsync(Scenario());
        await h.SendAsync("one");
        await h.SendAsync("two");
        await h.RevertToUserMessageAsync(1);
        await h.SendAsync("two again");

        await h.RevertToUserMessageAsync(1);
        await h.SendAsync("three");

        var forks = h.Received("session/fork");
        Assert.Equal(2, forks.Count);
        Assert.Equal("fake-session-2", (string?)forks[1]["sessionId"]);
        Assert.Equal("m-one", ForkPointOf(forks[1]));
        Assert.Equal("fake-session-3", (string?)h.Received("session/prompt").Last()["sessionId"]);
        Assert.Equal("three", h.PromptTexts().Last());
    }

    [Fact]
    public async Task A_fork_the_agent_refuses_cancels_the_revert_and_changes_nothing()
    {
        using var h = await ChatHarness.CreateAsync(new
        {
            agentCapabilities = CanFork(), agentName = AgentPresets.ClaudeCodeAgentName, failFork = true, turns = Turns()
        });
        await h.SendAsync("one");
        await h.SendAsync("two");
        var before = await StateOf(h);

        var refused = await Assert.ThrowsAsync<ForkFailedException>(() => h.RevertToUserMessageAsync(1));

        Assert.Contains("Fork failed", refused.Message);
        Assert.Single(h.Received("session/fork"));
        Assert.Equal(before, await StateOf(h));
        Assert.Equal("fake-session-1", before.AgentSession);
        Assert.Contains(h.Messages, m => m.Content.Contains("Not reverted") && m.Content.Contains("Fork failed"));

        // The chat goes on in its own agent session.
        await h.SendAsync("three");
        Assert.Equal("fake-session-1", (string?)h.Received("session/prompt").Last()["sessionId"]);
    }

    [Fact]
    public async Task A_fork_that_does_not_answer_in_time_cancels_the_revert()
    {
        using var h = await ChatHarness.CreateAsync(new
            {
                agentCapabilities = CanFork(),
                agentName = AgentPresets.ClaudeCodeAgentName,
                answerDelayMs = new Dictionary<string, int> { ["session/fork"] = 1500 },
                turns = Turns()
            },
            o => o.NewSessionOnRunningAgentTimeout = TimeSpan.FromMilliseconds(300));
        await h.SendAsync("one");
        await h.SendAsync("two");

        var refused = await Assert.ThrowsAsync<ForkFailedException>(() => h.RevertToUserMessageAsync(1));

        Assert.Contains("did not fork its session within", refused.Message);
        Assert.Equal("two", h.ReadFile("a.txt"));
        Assert.Equal("fake-session-1", (await h.IndexEntryAsync()).AcpSessionId);
    }

    [Fact]
    public async Task A_revert_after_the_agent_was_killed_starts_it_loads_the_session_and_forks()
    {
        // Stop kills an agent that ignores it (ADR-038); the next revert must not find "no agent" and give up.
        using var h = await ChatHarness.CreateAsync(new
        {
            agentCapabilities = new { loadSession = true, sessionCapabilities = new { fork = new { }, close = new { } } },
            agentName = AgentPresets.ClaudeCodeAgentName,
            // What the reloaded session holds (a real agent replays its stored history).
            replayOnLoad = new object[]
            {
                new { sessionUpdate = "agent_message_chunk", messageId = "m-one", content = new { type = "text", text = "wrote one" } },
                new { sessionUpdate = "agent_message_chunk", messageId = "m-two", content = new { type = "text", text = "wrote two" } }
            },
            turns = Turns()
        });
        h.WriteFile("a.txt", "orig");
        await h.SendAsync("one");
        await h.SendAsync("two");
        var first = Assert.Single(h.AgentProcessIds());
        ChatHarness.Kill(first);
        await h.WaitUntilAsync(() => !ChatHarness.IsRunning(first), "the agent to exit");

        await h.RevertToUserMessageAsync(1);

        Assert.Equal(2, h.AgentProcessIds().Count);
        Assert.Equal("fake-session-1", (string?)Assert.Single(h.Received("session/load"))["sessionId"]);
        Assert.Equal("m-one", ForkPointOf(Assert.Single(h.Received("session/fork"))));
        Assert.Equal("one", h.ReadFile("a.txt"));
        Assert.Equal(new[] { "one", "wrote one" }, h.Messages.Select(m => m.Content).ToArray());
    }

    [Fact]
    public async Task A_kept_reply_without_an_agent_message_id_cannot_be_forked_at()
    {
        using var h = await ChatHarness.CreateAsync(new
        {
            agentCapabilities = CanFork(),
            agentName = AgentPresets.ClaudeCodeAgentName,
            turns = new object[] { new { steps = new object[] { new { say = "no id" } } } }
        });
        await h.SendAsync("one");
        await h.SendAsync("two");

        await Assert.ThrowsAsync<ForkFailedException>(() => h.RevertToUserMessageAsync(1));

        Assert.Empty(h.Received("session/fork"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_fork_suffix_of_an_agent_title_is_dropped_when_the_agent_forks(bool canFork)
    {
        // The Claude Agent SDK names a fork "<title> (fork)", and claude-agent-acp publishes that title.
        using var h = await ChatHarness.CreateAsync(new
        {
            agentCapabilities = canFork ? CanFork() : new { loadSession = false },
            turns = new object[]
            {
                new { steps = new object[]
                {
                    new { update = new { sessionUpdate = "session_info_update", title = "Pelican facts (fork) (fork)" } },
                    new { say = "ok", messageId = "m-ok" }
                } }
            }
        });

        await h.SendAsync("hi");

        Assert.Equal(canFork ? "Pelican facts" : "Pelican facts (fork) (fork)", (await h.IndexEntryAsync()).Title);
    }
}
