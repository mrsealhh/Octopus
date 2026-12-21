using System.Net;
using System.Net.Sockets;
using Octopus.Platform;

namespace Octopus.Ssh.Tests;

public class SshHostTesterTests
{
    private sealed class FakeRunner(ProcessResult result) : IProcessRunner
    {
        public List<string> Arguments { get; } = [];

        public Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> arguments, IReadOnlyDictionary<string, string>? environment = null, string? workingDirectory = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Arguments.AddRange(arguments);
            return Task.FromResult(result);
        }
    }

    private static Task<SshTestResult> Run(ProcessResult result, SshHostDraft draft) => new SshHostTester(new FakeRunner(result)).TestAsync(draft);

    [Fact]
    public void Every_field_is_an_argument_of_its_own_and_nothing_is_written_to_the_known_hosts()
    {
        var args = SshHostTester.Arguments(new SshHostDraft("盒子", "10.0.0.5", "root", "2222", "~/.ssh/my key", "bastion"));

        Assert.Equal(["-p", "2222", "-l", "root", "-i", "~/.ssh/my key", "-J", "bastion", "--", "10.0.0.5", "exit 0"], args.Skip(args.ToList().IndexOf("-p")));
        Assert.Contains("BatchMode=yes", args);
        Assert.Contains("StrictHostKeyChecking=no", args);
        Assert.Contains(args, a => a.StartsWith("UserKnownHostsFile=", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_a_host_name_the_alias_is_the_host_and_mosh_looks_for_its_server()
    {
        var args = SshHostTester.Arguments(new SshHostDraft("box", Protocol: SshHostProtocol.Mosh));

        Assert.Equal(["--", "box", "command -v mosh-server"], args.TakeLast(3));
    }

    [Fact]
    public async Task A_run_that_exits_with_zero_is_a_connection()
    {
        Assert.Equal(SshTestOutcome.Connected, (await Run(new ProcessResult(0, "", "", false), new SshHostDraft("a"))).Outcome);
    }

    [Fact]
    public async Task A_refused_login_means_the_host_answered_but_needs_more()
    {
        var result = await Run(new ProcessResult(255, "", "ops@a: Permission denied (publickey,password).\n", false), new SshHostDraft("a"));

        Assert.Equal(SshTestOutcome.AuthenticationNeeded, result.Outcome);
        Assert.Contains("Permission denied", result.Detail);
    }

    [Fact]
    public async Task A_failed_connection_says_what_ssh_said()
    {
        var result = await Run(new ProcessResult(255, "", "ssh: Could not resolve hostname nope: Name or service not known\n", false), new SshHostDraft("nope"));

        Assert.Equal(SshTestOutcome.Failed, result.Outcome);
        Assert.Contains("Could not resolve hostname", result.Detail);
    }

    [Fact]
    public async Task A_timeout_is_a_failure()
    {
        Assert.Equal(SshTestOutcome.Failed, (await Run(new ProcessResult(-1, "", "", true), new SshHostDraft("a"))).Outcome);
    }

    [Fact]
    public async Task Mosh_without_its_server_on_the_host_is_told_apart_from_a_failed_connection()
    {
        var mosh = new SshHostDraft("a", Protocol: SshHostProtocol.Mosh);

        Assert.Equal(SshTestOutcome.MoshServerMissing, (await Run(new ProcessResult(1, "", "", false), mosh)).Outcome);
        Assert.Equal(SshTestOutcome.Failed, (await Run(new ProcessResult(255, "", "Connection refused", false), mosh)).Outcome);
    }

    [Fact]
    public async Task Telnet_is_tried_with_a_connection_to_the_port()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var tester = new SshHostTester(new FakeRunner(new ProcessResult(1, "", "", false)));

        var open = await tester.TestAsync(new SshHostDraft("路由器", "127.0.0.1", Port: port.ToString(), Protocol: SshHostProtocol.Telnet));
        listener.Stop();
        var closed = await tester.TestAsync(new SshHostDraft("路由器", "127.0.0.1", Port: port.ToString(), Protocol: SshHostProtocol.Telnet));

        Assert.Equal(SshTestOutcome.Connected, open.Outcome);
        Assert.Equal(SshTestOutcome.Failed, closed.Outcome);
    }

    [Fact]
    public async Task A_program_that_cannot_start_is_a_failure_not_an_exception()
    {
        var result = await new SshHostTester(new ThrowingRunner()).TestAsync(new SshHostDraft("a"));

        Assert.Equal(SshTestOutcome.Failed, result.Outcome);
        Assert.Contains("no ssh", result.Detail);
    }

    [Fact]
    public void Custom_test_command_replaces_default_exit_zero_for_ssh_hosts()
    {
        var args = SshHostTester.Arguments(new SshHostDraft("deploy", "10.0.0.8", "deployer", TestCommand: "preflight"));

        Assert.Equal(["--", "10.0.0.8", "preflight"], args.TakeLast(3));
    }

    [Fact]
    public async Task Non_255_exit_code_distinguishes_command_rejection_from_auth_failure()
    {
        var rejected = await Run(new ProcessResult(1, "", "command not allowed\n", false), new SshHostDraft("deploy"));
        var rejectedStdout = await Run(new ProcessResult(126, "command not allowed\n", "", false), new SshHostDraft("deploy"));
        var authFailed = await Run(new ProcessResult(255, "", "Permission denied (publickey).\n", false), new SshHostDraft("deploy"));

        Assert.Equal(SshTestOutcome.CommandRejected, rejected.Outcome);
        Assert.Equal("command not allowed", rejected.Detail);
        Assert.Equal(SshTestOutcome.CommandRejected, rejectedStdout.Outcome);
        Assert.Equal("command not allowed", rejectedStdout.Detail);
        Assert.Equal(SshTestOutcome.AuthenticationNeeded, authFailed.Outcome);
    }

    [Fact]
    public void Config_writer_and_parser_round_trip_custom_test_command()
    {
        var draft = new SshHostDraft("deploy-box", "10.0.0.9", "ops", TestCommand: "preflight");
        var inserted = SshConfigWriter.Insert("", draft);
        var tempDir = Directory.CreateTempSubdirectory("octopus-ssh-test-");
        try
        {
            var configPath = Path.Combine(tempDir.FullName, "config");
            File.WriteAllText(configPath, inserted);
            var parsed = Assert.Single(SshConfigParser.Parse(configPath, tempDir.FullName));
            Assert.Equal("preflight", parsed.TestCommand);
            Assert.Equal("preflight", parsed.ToDraft().TestCommand);

            var updated = SshConfigWriter.Update(inserted, "deploy-box", draft with { TestCommand = "healthcheck --fast" });
            Assert.NotNull(updated);
            File.WriteAllText(configPath, updated);
            var reparsed = Assert.Single(SshConfigParser.Parse(configPath, tempDir.FullName));
            Assert.Equal("healthcheck --fast", reparsed.TestCommand);

            var cleared = SshConfigWriter.Update(updated, "deploy-box", draft with { TestCommand = null });
            Assert.NotNull(cleared);
            File.WriteAllText(configPath, cleared);
            var clearedHost = Assert.Single(SshConfigParser.Parse(configPath, tempDir.FullName));
            Assert.Null(clearedHost.TestCommand);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Test_command_with_line_break_is_rejected_by_validation()
    {
        var issues = new SshHostDraft("deploy", "10.0.0.9", TestCommand: "preflight\nwhoami").Validate([]);

        var issue = Assert.Single(issues);
        Assert.Equal(SshHostField.TestCommand, issue.Field);
        Assert.Equal(SshHostProblem.TestCommand, issue.Problem);
    }

    private sealed class ThrowingRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> arguments, IReadOnlyDictionary<string, string>? environment = null, string? workingDirectory = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("no ssh");
    }
}
