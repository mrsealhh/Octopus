using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;

namespace Octopus.Acp.Tests;

public class AcpHardeningTests
{
    [Fact]
    public async Task Cancel_that_cannot_be_written_before_its_deadline_closes_the_peer_once()
    {
        await using var transport = new ScriptedAcpTransport { BlockCancelWrite = true };
        var events = new ConcurrentQueue<AcpRuntimeEvent>();
        TimeSpan? closeElapsed = null;
        await using var runtime = new AcpSessionRuntime(transport, new AcpSessionRuntimeOptions
        {
            CancelDeliveryTimeout = TimeSpan.FromMilliseconds(1800),
        });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        runtime.EventReceived += evt =>
        {
            if (evt is AcpClosedEvent)
            {
                closeElapsed ??= sw.Elapsed;
            }
            events.Enqueue(evt);
        };

        await runtime.StartSessionAsync("/tmp/repo");
        var prompt = runtime.PromptAsync("work");
        await transport.WaitForSentAsync("session/prompt");

        sw.Restart();
        await runtime.CancelAsync();
        await Task.Delay(500);
        await runtime.CancelAsync();
        var secondCancelAt = sw.Elapsed;

        var closed = await WaitForEventAsync<AcpClosedEvent>(events, TimeSpan.FromSeconds(5));
        var measuredClose = closeElapsed ?? sw.Elapsed;
        Assert.Contains("Cancel request could not be delivered to the ACP transport", closed.Reason.Message);
        Assert.Equal(1, transport.CancelWriteCount);
        Assert.True(
            measuredClose < secondCancelAt + TimeSpan.FromMilliseconds(1500),
            $"Repeated cancel extended the deadline: closed at {measuredClose.TotalMilliseconds:F0} ms after second cancel at {secondCancelAt.TotalMilliseconds:F0} ms.");
        Assert.False(prompt.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Cancel_written_before_its_deadline_does_not_close_the_peer()
    {
        await using var transport = new ScriptedAcpTransport { BlockCancelWrite = true };
        await using var runtime = new AcpSessionRuntime(transport, new AcpSessionRuntimeOptions
        {
            CancelDeliveryTimeout = TimeSpan.FromMilliseconds(600),
        });
        var events = new ConcurrentQueue<AcpRuntimeEvent>();
        runtime.EventReceived += events.Enqueue;

        await runtime.StartSessionAsync("/tmp/repo");
        var prompt = runtime.PromptAsync("work");
        await transport.WaitForSentAsync("session/prompt");
        await runtime.CancelAsync();
        await Task.Delay(30);
        transport.ReleaseCancelWrite();
        await transport.WaitForSentAsync("session/cancel");
        await Task.Delay(700);

        Assert.False(runtime.IsClosed);
        Assert.DoesNotContain(events.OfType<AcpClosedEvent>(), e => e.Reason.Message.Contains("Cancel request could not be delivered", StringComparison.Ordinal));
        Assert.False(prompt.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Eof_close_drains_final_frame_and_uses_exit_metadata()
    {
        await using var transport = new ScriptedAcpTransport();
        var events = new ConcurrentQueue<AcpRuntimeEvent>();
        await using var runtime = new AcpSessionRuntime(transport, new AcpSessionRuntimeOptions
        {
            DescribeEofCloseAsync = _ => Task.FromResult<string?>("ACP process exited (exit code 42)."),
        });
        runtime.EventReceived += events.Enqueue;

        await runtime.StartSessionAsync("/tmp/repo");
        transport.EnqueueIncoming(Json(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = "sess-1",
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = "final frame" },
                },
            },
        }));
        transport.CompleteInput();

        var closed = await WaitForEventAsync<AcpClosedEvent>(events, TimeSpan.FromSeconds(2));
        Assert.Contains("exit code 42", closed.Reason.Message);
        Assert.Contains(events.OfType<AcpTextDeltaEvent>(), e => e.Text == "final frame");
    }

    [Fact]
    public async Task Antigravity_auth_banner_fails_with_signin_message_without_leaking_oauth_url()
    {
        await using var transport = new ScriptedAcpTransport();
        transport.EnqueueIncoming("Open the following link to authenticate:");
        transport.EnqueueIncoming("https://accounts.google.com/o/oauth2/auth?client_id=secret123");
        var events = new ConcurrentQueue<AcpRuntimeEvent>();
        await using var runtime = new AcpSessionRuntime(transport, new AcpSessionRuntimeOptions
        {
            Dialect = new AntigravityAcpDialect(),
        });
        runtime.EventReceived += events.Enqueue;

        var ex = await Assert.ThrowsAsync<AcpConnectionClosedException>(() => runtime.StartSessionAsync("/tmp/repo"));
        Assert.Contains("Antigravity CLI requires sign-in. Sign in with 'agy' in a terminal on this host.", ex.Message);
        var diagnostics = string.Join('\n', events.OfType<AcpDiagnosticEvent>().Select(e => e.Message));
        Assert.DoesNotContain("accounts.google.com", diagnostics);
        Assert.DoesNotContain("secret123", diagnostics);
        Assert.DoesNotContain("accounts.google.com", ex.Message);
        Assert.DoesNotContain("secret123", ex.Message);
    }


    [Fact]
    public async Task Duplicate_cancel_while_first_write_is_pending_is_not_enqueued_twice()
    {
        await using var transport = new ScriptedAcpTransport { BlockCancelWrite = true };
        await using var runtime = new AcpSessionRuntime(transport, new AcpSessionRuntimeOptions
        {
            CancelDeliveryTimeout = TimeSpan.FromSeconds(2),
        });

        await runtime.StartSessionAsync("/tmp/repo");
        var prompt = runtime.PromptAsync("work");
        await transport.WaitForSentAsync("session/prompt");

        await runtime.CancelAsync();
        await runtime.CancelAsync();
        transport.ReleaseCancelWrite();
        await Task.Delay(150);

        Assert.Equal(1, transport.CancelWriteCount);
        Assert.False(runtime.IsClosed);
        Assert.False(prompt.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Duplicate_cancel_with_zero_delivery_timeout_is_still_coalesced()
    {
        await using var transport = new ScriptedAcpTransport { BlockCancelWrite = true };
        await using var runtime = new AcpSessionRuntime(transport, new AcpSessionRuntimeOptions
        {
            CancelDeliveryTimeout = TimeSpan.Zero,
        });

        await runtime.StartSessionAsync("/tmp/repo");
        var prompt = runtime.PromptAsync("work");
        await transport.WaitForSentAsync("session/prompt");

        await runtime.CancelAsync();
        await runtime.CancelAsync();
        transport.ReleaseCancelWrite();
        await Task.Delay(150);

        Assert.Equal(1, transport.CancelWriteCount);
        Assert.False(runtime.IsClosed);
        Assert.False(prompt.IsCompletedSuccessfully);
    }

    [Fact]
    public void Antigravity_line_with_banner_and_signin_url_is_fatal_and_redacted()
    {
        var handling = new AntigravityAcpDialect().ClassifyNonJsonStdoutLine(
            "Open the following link to authenticate: https://accounts.google.com/o/oauth2/auth?client_id=secret123");

        Assert.NotNull(handling);
        Assert.True(handling.RedactFromDiagnostics);
        Assert.NotNull(handling.FatalErrorMessage);
    }

    [Fact]
    public void Antigravity_prompt_error_without_error_message_returns_null()
    {
        var error = new AcpRpcException(-32603, "Cloud Code Assist API error (500): {\"error\":{}}");

        Assert.Null(new AntigravityAcpDialect().FormatPromptError(error));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_after_new_turn_is_not_coalesced_with_prior_turn_cancel(bool useV2)
    {
        await using var transport = new ScriptedAcpTransport { BlockCancelWrite = true, UseV2 = useV2 };
        await using var runtime = new AcpSessionRuntime(transport, new AcpSessionRuntimeOptions
        {
            CancelDeliveryTimeout = TimeSpan.FromSeconds(2),
        });

        await runtime.StartSessionAsync("/tmp/repo");
        var prompt1 = runtime.PromptAsync("turn one");
        var prompt1Id = await transport.WaitForRequestIdAsync("session/prompt");
        await runtime.CancelAsync();
        await Task.Delay(50);

        if (useV2)
        {
            transport.EnqueueIncoming(Json(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = prompt1Id,
                ["result"] = new JsonObject { ["messageId"] = "m-1" },
            }));
            transport.EnqueueIncoming(Json(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "session/update",
                ["params"] = new JsonObject
                {
                    ["sessionId"] = "sess-1",
                    ["update"] = new JsonObject { ["sessionUpdate"] = "state_update", ["state"] = "idle", ["stopReason"] = "cancelled" },
                },
            }));
        }
        else
        {
            transport.EnqueueIncoming(Json(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = prompt1Id,
                ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
            }));
        }
        Assert.Equal("cancelled", (await prompt1.WaitAsync(TimeSpan.FromSeconds(2))).StopReason);

        var prompt2 = runtime.PromptAsync("turn two");
        await Task.Delay(100);
        await runtime.CancelAsync();
        transport.ReleaseCancelWrite();

        await transport.WaitForCancelWriteCountAsync(2, TimeSpan.FromSeconds(2));
        Assert.False(runtime.IsClosed);
        Assert.False(prompt2.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Synchronously_blocking_eof_description_still_closes_peer_promptly_with_fallback_reason()
    {
        await using var transport = new ScriptedAcpTransport();
        using var releaseBlocker = new ManualResetEventSlim(false);
        var closeReasonTcs = new TaskCompletionSource<AcpConnectionClosedException?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var peer = new AcpJsonRpcPeer(transport, new AcpPeerHandlers
        {
            EofDescriptionTimeout = TimeSpan.FromMilliseconds(80),
            DescribeEofCloseAsync = _ =>
            {
                releaseBlocker.Wait(TimeSpan.FromSeconds(5));
                return Task.FromResult<string?>("slow process exit description");
            },
            OnClose = error => closeReasonTcs.TrySetResult(error as AcpConnectionClosedException),
        });
        peer.Start();

        try
        {
            transport.CompleteInput();
            var closeReason = await closeReasonTcs.Task.WaitAsync(TimeSpan.FromSeconds(4));

            Assert.True(peer.IsClosed);
            Assert.Equal("ACP transport closed.", closeReason?.Message);
        }
        finally
        {
            releaseBlocker.Set();
        }
    }

    [Fact]
    public async Task Never_completing_eof_description_still_closes_peer_promptly_with_fallback_reason()
    {
        await using var transport = new ScriptedAcpTransport();
        var events = new ConcurrentQueue<AcpRuntimeEvent>();
        var never = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new AcpSessionRuntime(transport, new AcpSessionRuntimeOptions
        {
            DescribeEofCloseAsync = _ => never.Task,
        });
        runtime.EventReceived += events.Enqueue;

        await runtime.StartSessionAsync("/tmp/repo");
        transport.CompleteInput();

        var closed = await WaitForEventAsync<AcpClosedEvent>(events, TimeSpan.FromSeconds(5));
        Assert.Equal("ACP transport closed.", closed.Reason.Message);
    }

    [Fact]
    public async Task Eof_timeout_cancellation_callbacks_stay_off_the_read_loop_and_preserve_fallback_close_reason()
    {
        for (var round = 0; round < 8; round++)
        {
            var outcome = await RunEofCancellationCallbackRoundAsync();
            Assert.True(outcome.CallbackRan, $"EOF cancellation callback did not run in round {round}.");
            // Well below the callback's 4-second block (a read-loop-blocking regression) yet far above even
            // a heavily loaded runner's scheduling noise for the correct 35 ms timeout path.
            Assert.True(outcome.Elapsed < TimeSpan.FromMilliseconds(1500), $"EOF cancellation callbacks ran on the read loop for {outcome.ElapsedMilliseconds} ms in round {round}.");
            Assert.Equal("ACP transport closed.", outcome.CloseMessage);
        }
    }

    [Fact]
    public async Task Faulting_eof_hook_after_timeout_never_raises_unobserved_task_exception()
    {
        var marker = $"eof-hook-fault-{Guid.NewGuid():N}";
        var unobservedCount = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            if (args.Exception.Flatten().InnerExceptions.Any(ex => ex.Message.Contains(marker, StringComparison.Ordinal)))
            {
                Interlocked.Increment(ref unobservedCount);
            }
        };
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            for (var round = 0; round < 8; round++)
            {
                await RunFaultingEofHookRoundAsync(marker);
            }
            await Task.Delay(150);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(100);

            Assert.Equal(0, Volatile.Read(ref unobservedCount));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    [Theory]
    [InlineData("https://accounts.google.com/o/oauth2/auth?client_id=secret123")]
    [InlineData("http://accounts.google.com/o/oauth2/auth?client_id=secret123")]
    [InlineData("https:\\/\\/accounts.google.com\\/o\\/oauth2\\/auth?client_id=secret123")]
    [InlineData("https:\\/\\/accounts.google.com")]
    [InlineData("https:\\u002f\\u002faccounts.google.com/o/oauth2/auth?client_id=secret123")]
    [InlineData("https:\\u002F\\u002Faccounts.google.com\\u002Fo\\u002Foauth2\\u003Fclient_id=secret123")]
    public void Google_signin_url_redactor_matches_literal_and_json_slash_escaped_urls(string url)
    {
        var input = $"authenticate at {url} now";
        var redacted = AcpSignInUrlRedactor.Redact(input);

        Assert.True(AcpSignInUrlRedactor.ContainsSignInUrl(input));
        Assert.DoesNotContain("accounts.google.com", redacted);
        Assert.DoesNotContain("secret123", redacted);
        Assert.Contains("[REDACTED_GOOGLE_SIGN_IN_URL]", redacted);
    }

    [Fact]
    public void Google_signin_url_redactor_rejects_host_suffix_lookalikes()
    {
        const string text = "authenticate at https://accounts.google.com.example.org/path?client_id=secret123 now";

        Assert.False(AcpSignInUrlRedactor.ContainsSignInUrl(text));
        Assert.Equal(text, AcpSignInUrlRedactor.Redact(text));
        Assert.Null(new AntigravityAcpDialect().ClassifyNonJsonStdoutLine(text));
    }

    [Theory]
    [InlineData("https://accounts.google.com:443@example.org/path")]
    [InlineData("https://accounts.google.com:pass@example.org/path")]
    [InlineData("https://accounts.google.com@example.org/path")]
    public void Google_signin_url_redactor_rejects_uri_userinfo_authority_lookalikes(string url)
    {
        var text = $"authenticate at {url} now";

        Assert.False(AcpSignInUrlRedactor.ContainsSignInUrl(text));
        Assert.Equal(text, AcpSignInUrlRedactor.Redact(text));
        Assert.Null(new AntigravityAcpDialect().ClassifyNonJsonStdoutLine(text));
    }

    [Fact]
    public void Slash_escaped_google_signin_redaction_preserves_valid_json_strings()
    {
        string[] rawJsons =
        [
            "{\"msg\":\"see https:\\/\\/accounts.google.com\\/o\\/oauth2?a=1\"}",
            """
            {"msg":"see \"https:\/\/accounts.google.com\/o\/oauth2?a=1\" done"}
            """,
        ];

        foreach (var rawJson in rawJsons)
        {
            var redacted = AcpSignInUrlRedactor.Redact(rawJson);

            using var document = JsonDocument.Parse(redacted);
            var message = document.RootElement.GetProperty("msg").GetString() ?? "";
            Assert.Contains("[REDACTED_GOOGLE_SIGN_IN_URL]", message);
            Assert.DoesNotContain("accounts.google.com", redacted);
            Assert.DoesNotContain("a=1", redacted);
        }
    }

    [Fact]
    public void Unpaired_surrogate_error_data_fallback_preserves_escaped_quote_after_google_signin_url()
    {
        const string rawData = "{\"sibling\":\"\\ud800\",\"details\":\"\\\"https://accounts.google.com/o/oauth2?secret=1\\\"\"}";
        using var document = JsonDocument.Parse(rawData);

        var ex = new AcpRpcException(-32603, "Authentication required", document.RootElement.Clone());

        Assert.True(ex.ErrorData.HasValue);
        var errorData = ex.ErrorData.Value;
        Assert.Equal(JsonValueKind.Object, errorData.ValueKind);
        Assert.True(errorData.TryGetProperty("details", out var details));
        Assert.Equal("\"[REDACTED_GOOGLE_SIGN_IN_URL]\"", details.GetString());
        var raw = errorData.GetRawText();
        Assert.Contains("\\\"[REDACTED_GOOGLE_SIGN_IN_URL]\\\"", raw);
        Assert.DoesNotContain("accounts.google.com", raw);
        Assert.DoesNotContain("secret=1", raw);
    }

    [Fact]
    public void Unpaired_surrogate_error_data_fallback_redacts_json_unicode_escapes_in_google_signin_urls()
    {
        string[] rawDataCases =
        [
            "{\"sibling\":\"\\ud800\",\"details\":\"https://accounts.google.com/o/oauth2/auth?client_id=abc\\u0026state=secret_state_999\"}",
            "{\"sibling\":\"\\ud800\",\"details\":\"\\\"https:\\/\\/accounts.google.com\\/o\\u002foauth2\\u002fauth\\u003fclient_id\\u003dabc\\u0026state\\u003dsecret_state_999\\u0023frag\\\"\"}",
        ];

        foreach (var rawData in rawDataCases)
        {
            using var document = JsonDocument.Parse(rawData);

            var ex = new AcpRpcException(-32603, "Authentication required", document.RootElement.Clone());

            Assert.True(ex.ErrorData.HasValue);
            var errorData = ex.ErrorData.Value;
            Assert.Equal(JsonValueKind.Object, errorData.ValueKind);
            Assert.True(errorData.TryGetProperty("sibling", out _));
            Assert.True(errorData.TryGetProperty("details", out var details));
            Assert.Contains("[REDACTED_GOOGLE_SIGN_IN_URL]", details.GetString() ?? "");
            var raw = errorData.GetRawText();
            Assert.DoesNotContain("accounts.google.com", raw);
            Assert.DoesNotContain("client_id", raw);
            Assert.DoesNotContain("secret_state_999", raw);
            Assert.DoesNotContain("frag", raw);
        }
    }

    [Fact]
    public void Truncated_json_fallback_redacts_json_slash_escaped_google_signin_urls()
    {
        const string truncated = "{\"details\":\"https:\\/\\/accounts.google.com\\/o\\/oauth2\\/auth?client_id=secret123";

        var sanitized = AcpSessionRuntime.SanitizeWireMessage(truncated);

        Assert.DoesNotContain("accounts.google.com", sanitized);
        Assert.DoesNotContain("secret123", sanitized);
        Assert.Contains("[REDACTED_GOOGLE_SIGN_IN_URL]", sanitized);
    }

    [Fact]
    public void Error_data_and_wire_fallback_redact_slash_escaped_urls_beside_unpaired_surrogates()
    {
        const string rawData = "{\"sibling\":\"\\ud800\",\"details\":\"https:\\/\\/accounts.google.com\\/o\\/oauth2\\/auth?client_id=secret123\"}";
        using var document = JsonDocument.Parse(rawData);

        var ex = new AcpRpcException(-32603, "Authentication required", document.RootElement.Clone());
        var errorDataText = ex.ErrorData?.GetRawText() ?? "";
        var dataSummary = ex.DataSummary() ?? "";
        var sanitizedWire = AcpSessionRuntime.SanitizeWireMessage(
            "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32603,\"message\":\"Authentication required\",\"data\":" + rawData + "}}");

        Assert.DoesNotContain("accounts.google.com", errorDataText);
        Assert.DoesNotContain("secret123", errorDataText);
        Assert.DoesNotContain("accounts.google.com", dataSummary);
        Assert.DoesNotContain("secret123", dataSummary);
        Assert.DoesNotContain("accounts.google.com", sanitizedWire);
        Assert.DoesNotContain("secret123", sanitizedWire);
    }

    [Fact]
    public async Task Prefixed_antigravity_signin_url_on_stdout_fails_without_leaking_oauth_url()
    {
        await using var transport = new ScriptedAcpTransport();
        transport.EnqueueIncoming("cli bootstrap: visit https://accounts.google.com/o/oauth2/auth?client_id=secret123 now");
        transport.CompleteInput();
        var events = new ConcurrentQueue<AcpRuntimeEvent>();
        await using var runtime = new AcpSessionRuntime(transport, new AcpSessionRuntimeOptions
        {
            Dialect = new AntigravityAcpDialect(),
        });
        runtime.EventReceived += events.Enqueue;

        var ex = await Assert.ThrowsAsync<AcpConnectionClosedException>(() => runtime.StartSessionAsync("/tmp/repo"));
        Assert.Contains("Antigravity CLI requires sign-in. Sign in with 'agy' in a terminal on this host.", ex.Message);
        var diagnostics = string.Join('\n', events.OfType<AcpDiagnosticEvent>().Select(e => e.Message));
        Assert.DoesNotContain("accounts.google.com", diagnostics);
        Assert.DoesNotContain("secret123", diagnostics);
        Assert.DoesNotContain("accounts.google.com", ex.Message);
        Assert.DoesNotContain("secret123", ex.Message);
    }

    [Fact]
    public async Task Json_rpc_error_message_and_error_data_redact_google_signin_urls()
    {
        await using var transport = new ScriptedAcpTransport
        {
            SessionNewErrorMessage = "Sign in at https://accounts.google.com/o/oauth2/auth?client_id=secret123",
            SessionNewErrorData = new JsonObject
            {
                ["details"] = "oauth callback https://accounts.google.com/o/oauth2/auth?client_id=secret123",
            },
        };
        var events = new ConcurrentQueue<AcpRuntimeEvent>();
        await using var runtime = new AcpSessionRuntime(transport, new AcpSessionRuntimeOptions());
        runtime.EventReceived += events.Enqueue;

        var ex = await Assert.ThrowsAsync<AcpRpcException>(() => runtime.StartSessionAsync("/tmp/repo"));
        var diagnostics = string.Join('\n', events.OfType<AcpDiagnosticEvent>().Select(e => e.Message));
        Assert.DoesNotContain("accounts.google.com", ex.Message);
        Assert.DoesNotContain("secret123", ex.Message);
        Assert.DoesNotContain("accounts.google.com", ex.DataSummary() ?? "");
        Assert.DoesNotContain("secret123", ex.DataSummary() ?? "");
        Assert.DoesNotContain("accounts.google.com", diagnostics);
        Assert.DoesNotContain("secret123", diagnostics);
    }


    [Fact]
    public async Task Json_rpc_error_data_redacts_google_signin_urls_in_property_names()
    {
        await using var transport = new ScriptedAcpTransport
        {
            SessionNewErrorMessage = "Authentication required",
            SessionNewErrorData = new JsonObject
            {
                ["https://accounts.google.com/o/oauth2/auth?client_id=secret123"] = "property name payload",
            },
        };
        var events = new ConcurrentQueue<AcpRuntimeEvent>();
        await using var runtime = new AcpSessionRuntime(transport, new AcpSessionRuntimeOptions());
        runtime.EventReceived += events.Enqueue;

        var ex = await Assert.ThrowsAsync<AcpRpcException>(() => runtime.StartSessionAsync("/tmp/repo"));
        var diagnostics = string.Join('\n', events.OfType<AcpDiagnosticEvent>().Select(e => e.Message));
        Assert.DoesNotContain("accounts.google.com", ex.DataSummary() ?? "");
        Assert.DoesNotContain("secret123", ex.DataSummary() ?? "");
        Assert.DoesNotContain("accounts.google.com", diagnostics);
        Assert.DoesNotContain("secret123", diagnostics);
    }

    [Fact]
    public async Task Duplicate_json_keys_in_error_data_cannot_orphan_start_or_leak_google_signin_urls()
    {
        await using var transport = new ScriptedAcpTransport
        {
            SessionNewErrorMessage = "Authentication required",
            SessionNewErrorDataRawJson = "{\"duplicate\":\"first https://accounts.google.com/o/oauth2/auth?client_id=secret123\",\"duplicate\":\"second\"}",
        };
        var events = new ConcurrentQueue<AcpRuntimeEvent>();
        await using var runtime = new AcpSessionRuntime(transport, new AcpSessionRuntimeOptions());
        runtime.EventReceived += events.Enqueue;

        var startTask = runtime.StartSessionAsync("/tmp/repo");
        var ex = await Assert.ThrowsAsync<AcpRpcException>(() => startTask.WaitAsync(TimeSpan.FromSeconds(2)));
        var diagnostics = string.Join('\n', events.OfType<AcpDiagnosticEvent>().Select(e => e.Message));
        Assert.DoesNotContain("accounts.google.com", ex.Message);
        Assert.DoesNotContain("secret123", ex.Message);
        Assert.DoesNotContain("accounts.google.com", ex.DataSummary() ?? "");
        Assert.DoesNotContain("secret123", ex.DataSummary() ?? "");
        Assert.DoesNotContain("accounts.google.com", diagnostics);
        Assert.DoesNotContain("secret123", diagnostics);
    }

    [Fact]
    public async Task Runtime_does_not_read_or_close_until_explicitly_started()
    {
        await using var transport = new ScriptedAcpTransport();
        transport.CompleteInput();
        var events = new ConcurrentQueue<AcpRuntimeEvent>();
        await using var runtime = new AcpSessionRuntime(transport, new AcpSessionRuntimeOptions());
        runtime.EventReceived += events.Enqueue;

        await Task.Delay(100);
        Assert.DoesNotContain(events, e => e is AcpClosedEvent);

        runtime.Start();
        var closed = await WaitForEventAsync<AcpClosedEvent>(events, TimeSpan.FromSeconds(2));
        Assert.Equal("ACP transport closed.", closed.Reason.Message);
    }

    [Fact]
    public async Task Start_after_close_does_not_launch_receive_or_write_loops()
    {
        await using var transport = new ScriptedAcpTransport();
        await using var peer = new AcpJsonRpcPeer(transport);

        peer.Close();
        peer.Start();
        await Task.Delay(75);

        Assert.Equal(0, transport.ReceiveLoopCount);
        Assert.Empty(transport.SentLines);
    }

    [Fact]
    public async Task Throwing_onclose_listener_still_lets_peer_close_cleanly()
    {
        await using var transport = new ScriptedAcpTransport();
        await using var peer = new AcpJsonRpcPeer(transport, new AcpPeerHandlers
        {
            OnClose = _ => throw new InvalidOperationException("listener failure"),
        });
        peer.Start();
        transport.CompleteInput();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (!peer.IsClosed && !cts.IsCancellationRequested)
        {
            await Task.Delay(10, cts.Token);
        }
        Assert.True(peer.IsClosed);
    }

    [Fact]
    public async Task Close_during_eof_description_cancels_description_token()
    {
        await using var transport = new ScriptedAcpTransport();
        var descriptionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var descriptionCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var peer = new AcpJsonRpcPeer(transport, new AcpPeerHandlers
        {
            EofDescriptionTimeout = TimeSpan.FromSeconds(10),
            DescribeEofCloseAsync = async ct =>
            {
                descriptionStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    descriptionCanceled.TrySetResult();
                }
                return null;
            },
        });
        peer.Start();
        transport.CompleteInput();

        await descriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        peer.Close();
        await descriptionCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static string Json(JsonNode node) => node.ToJsonString();

    private static async Task<(bool CallbackRan, TimeSpan Elapsed, long ElapsedMilliseconds, string? CloseMessage)> RunEofCancellationCallbackRoundAsync()
    {
        await using var transport = new ScriptedAcpTransport();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        AcpConnectionClosedException? closeReason = null;
        TimeSpan? closeElapsed = null;
        var callbackThreadId = 0;
        var never = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new ManualResetEventSlim(false);
        var callbackExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var peer = new AcpJsonRpcPeer(transport, new AcpPeerHandlers
        {
            EofDescriptionTimeout = TimeSpan.FromMilliseconds(35),
            DescribeEofCloseAsync = ct =>
            {
                _ = ct.Register(() =>
                {
                    Volatile.Write(ref callbackThreadId, Environment.CurrentManagedThreadId);
                    try
                    {
                        // Hold until the peer closes so a read-loop-blocking regression trips the timeout check,
                        // then release once measured so 8 consecutive rounds never starve the thread pool.
                        releaseCallback.Wait(TimeSpan.FromSeconds(4));
                    }
                    finally
                    {
                        callbackExited.TrySetResult();
                    }
                    throw new InvalidOperationException("throwing EOF cancellation callback");
                });
                return never.Task;
            },
            OnClose = error =>
            {
                closeElapsed ??= sw.Elapsed;
                closeReason = error as AcpConnectionClosedException;
            },
        });
        try
        {
            peer.Start();

            transport.CompleteInput();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while ((!peer.IsClosed || closeReason is null) && !cts.IsCancellationRequested)
            {
                await Task.Delay(3, cts.Token);
            }
            sw.Stop();
            var callbackWait = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref callbackThreadId) == 0 && callbackWait.Elapsed < TimeSpan.FromMilliseconds(3000))
            {
                await Task.Delay(3, cts.Token);
            }

            var elapsed = closeElapsed ?? sw.Elapsed;
            return (
                Volatile.Read(ref callbackThreadId) != 0,
                elapsed,
                (long)elapsed.TotalMilliseconds,
                closeReason?.Message);
        }
        finally
        {
            releaseCallback.Set();
            try { await callbackExited.Task.WaitAsync(TimeSpan.FromSeconds(2)); } catch (TimeoutException) { }
            releaseCallback.Dispose();
        }
    }

    private static async Task RunFaultingEofHookRoundAsync(string marker)
    {
        await using var transport = new ScriptedAcpTransport();
        await using var peer = new AcpJsonRpcPeer(transport, new AcpPeerHandlers
        {
            EofDescriptionTimeout = TimeSpan.FromMilliseconds(35),
            DescribeEofCloseAsync = async _ =>
            {
                await Task.Delay(35).ConfigureAwait(false);
                throw new InvalidOperationException(marker);
            },
        });
        peer.Start();
        transport.CompleteInput();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (!peer.IsClosed && !cts.IsCancellationRequested)
        {
            await Task.Delay(5, cts.Token);
        }
        if (!peer.IsClosed)
        {
            throw new TimeoutException("Timed out waiting for EOF peer close.");
        }
    }

    private static async Task<T> WaitForEventAsync<T>(ConcurrentQueue<AcpRuntimeEvent> events, TimeSpan timeout) where T : AcpRuntimeEvent
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!cts.IsCancellationRequested)
        {
            if (events.OfType<T>().FirstOrDefault() is { } found) return found;
            try { await Task.Delay(10, cts.Token); } catch (OperationCanceledException) { break; }
        }
        throw new TimeoutException($"Timed out waiting for {typeof(T).Name}.");
    }

    private sealed class ScriptedAcpTransport : IAcpTransport
    {
        private readonly Channel<string> _incoming = Channel.CreateUnbounded<string>();
        private readonly ConcurrentQueue<string> _sent = new();
        private readonly TaskCompletionSource _cancelWriteRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _cancelWriteCount;
        private int _receiveLoopCount;

        public bool BlockCancelWrite { get; init; }
        public string? SessionNewErrorMessage { get; init; }
        public JsonNode? SessionNewErrorData { get; init; }
        public string? SessionNewErrorDataRawJson { get; init; }
        public bool UseV2 { get; init; }
        public int CancelWriteCount => Volatile.Read(ref _cancelWriteCount);
        public int ReceiveLoopCount => Volatile.Read(ref _receiveLoopCount);
        public IEnumerable<string> SentLines => _sent;
        public int MaxLineBytes => 16 * 1024 * 1024;

        public void EnqueueIncoming(string line) => _incoming.Writer.TryWrite(line);
        public void CompleteInput() => _incoming.Writer.TryComplete();
        public void ReleaseCancelWrite() => _cancelWriteRelease.TrySetResult();

        public async Task WaitForSentAsync(string method)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!cts.IsCancellationRequested)
            {
                if (_sent.Any(line => line.Contains($"\"method\":\"{method}\"", StringComparison.Ordinal))) return;
                try { await Task.Delay(10, cts.Token); } catch (OperationCanceledException) { break; }
            }
            throw new TimeoutException($"Timed out waiting for {method}.");
        }

        public async Task<int> WaitForRequestIdAsync(string method, int occurrence = 1, TimeSpan? timeout = null)
        {
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(2));
            while (!cts.IsCancellationRequested)
            {
                var seen = 0;
                foreach (var line in _sent)
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("method", out var methodEl) || methodEl.GetString() != method) continue;
                    if (!root.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var id)) continue;
                    if (++seen == occurrence) return id;
                }
                try { await Task.Delay(10, cts.Token); } catch (OperationCanceledException) { break; }
            }
            throw new TimeoutException($"Timed out waiting for {method} request id occurrence {occurrence}.");
        }

        public async Task WaitForCancelWriteCountAsync(int count, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            while (!cts.IsCancellationRequested)
            {
                if (CancelWriteCount >= count) return;
                try { await Task.Delay(10, cts.Token); } catch (OperationCanceledException) { break; }
            }
            throw new TimeoutException($"Timed out waiting for {count} session/cancel writes (saw {CancelWriteCount}).");
        }

        public async Task SendAsync(string jsonLine, CancellationToken cancellationToken)
        {
            _sent.Enqueue(jsonLine);
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            var method = root.TryGetProperty("method", out var methodEl) ? methodEl.GetString() : null;
            var id = root.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var numericId) ? numericId : (int?)null;

            if (method == "session/cancel")
            {
                Interlocked.Increment(ref _cancelWriteCount);
                if (BlockCancelWrite)
                {
                    await _cancelWriteRelease.Task.WaitAsync(cancellationToken);
                    return;
                }
            }

            if (method == "session/prompt") return;
            if (id is not { } requestId) return;
            if (method == "session/new" && SessionNewErrorMessage is { } sessionNewError)
            {
                if (SessionNewErrorDataRawJson is { } rawData)
                {
                    EnqueueIncoming(
                        "{\"jsonrpc\":\"2.0\",\"id\":" + requestId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + ",\"error\":{\"code\":-32603,\"message\":" + JsonSerializer.Serialize(sessionNewError)
                        + ",\"data\":" + rawData + "}}");
                    return;
                }

                var error = new JsonObject
                {
                    ["code"] = -32603,
                    ["message"] = sessionNewError,
                };
                if (SessionNewErrorData is not null)
                {
                    error["data"] = SessionNewErrorData.DeepClone();
                }
                EnqueueIncoming(Json(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = requestId,
                    ["error"] = error,
                }));
                return;
            }

            var result = method switch
            {
                "initialize" when UseV2 => new JsonObject
                {
                    ["protocolVersion"] = 2,
                    ["info"] = new JsonObject { ["name"] = "scripted", ["version"] = "1.0.0" },
                    ["capabilities"] = new JsonObject(),
                },
                "initialize" => new JsonObject
                {
                    ["protocolVersion"] = 1,
                    ["agentInfo"] = new JsonObject { ["name"] = "scripted", ["version"] = "1.0.0" },
                },
                "session/new" => new JsonObject { ["sessionId"] = "sess-1" },
                _ => new JsonObject(),
            };
            EnqueueIncoming(Json(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = requestId,
                ["result"] = result,
            }));
        }

        public async Task RunReceiveLoopAsync(
            Action<JsonDocument> onMessage,
            Action<string> onOtherLine,
            Action<OversizedAcpLine> onOversized,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _receiveLoopCount);
            while (await _incoming.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (_incoming.Reader.TryRead(out var line))
                {
                    if (line.TrimStart().StartsWith('{'))
                    {
                        onMessage(JsonDocument.Parse(line));
                    }
                    else
                    {
                        onOtherLine(line);
                    }
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            CompleteInput();
            return ValueTask.CompletedTask;
        }
    }
}
