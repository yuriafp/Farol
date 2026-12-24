using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Farol.Testing;
using Farol.Tools.Tests.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Farol.Tools.Tests.Http;

/// <summary>Spec 006, 0.8.0: the real Farol executable over HTTP (AC-143 to AC-147).</summary>
public sealed class HttpTransportTests(ModernCopyFixture fixture) : IClassFixture<ModernCopyFixture>
{
    private const string OwnToken = "a-token-of-the-user's-own-0123456789";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AC143_both_loopback_addresses_serve_what_stdio_serves()
    {
        using var directory = new TempDirectory();
        await using var server = await FarolHttpServer.StartAsync(fixture.Copy.Root, directory.PathOf("http"), Ct);
        await using var stdio = await McpClient.CreateAsync(
            new StdioClientTransport(new StdioClientTransportOptions
            {
                Command = "dotnet",
                Arguments = [StdioEndToEndTests.HostAssemblyPath(), "--root", fixture.Copy.Root, "--autoload", "false"],
                EnvironmentVariables = ServerEnvironment.WithoutUsageLog(),
            }),
            cancellationToken: Ct);
        var expected = await SurfaceAsync(stdio);

        foreach (var host in Socket.OSSupportsIPv6 ? new[] { "127.0.0.1", "[::1]", "localhost" } : ["127.0.0.1"])
        {
            await using var client = await McpClient.CreateAsync(
                new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = new Uri($"http://{host}:{server.Url.Port}{server.Url.AbsolutePath}"),
                    AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {server.Token}" },
                }),
                // On a busy machine the first answer may take over the default 5 s; the SDK's client then falls back to
                // initialize but keeps sending the newer protocol's header, which the server refuses.
                new McpClientOptions { DiscoverProbeTimeout = Timeout.InfiniteTimeSpan },
                cancellationToken: Ct);
            Assert.Equal(expected, await SurfaceAsync(client));
        }
    }

    /// <summary>What a client sees: instructions, tools, prompts, resources, and a tool's answer.</summary>
    private static async Task<string> SurfaceAsync(McpClient client)
    {
        var tools = await client.ListToolsAsync(cancellationToken: Ct);
        var prompts = await client.ListPromptsAsync(cancellationToken: Ct);
        var resources = await client.ListResourcesAsync(cancellationToken: Ct);
        var answer = await client.CallToolAsync("dotnet_overview", new Dictionary<string, object?>(), cancellationToken: Ct);
        Assert.NotEqual(true, answer.IsError);
        Assert.NotEmpty(tools);

        // With a workspace, whose value the client mirrors into the Mcp-Param-Workspace header over HTTP.
        var named = await client.CallToolAsync("dotnet_overview", new Dictionary<string, object?> { ["workspace"] = "Modern.slnx" }, cancellationToken: Ct);
        Assert.NotEqual(true, named.IsError);
        return string.Join('\n',
            [client.ServerInstructions ?? "",
            .. tools.Select(t => JsonSerializer.Serialize(t.ProtocolTool, McpJsonUtilities.DefaultOptions)).Order(StringComparer.Ordinal),
            .. prompts.Select(p => JsonSerializer.Serialize(p.ProtocolPrompt, McpJsonUtilities.DefaultOptions)).Order(StringComparer.Ordinal),
            .. resources.Select(r => JsonSerializer.Serialize(r.ProtocolResource, McpJsonUtilities.DefaultOptions)).Order(StringComparer.Ordinal),
            .. answer.Content.OfType<TextContentBlock>().Select(t => t.Text)]);
    }

    [Fact]
    public async Task AC144_a_request_is_checked_for_its_host_then_an_origin_then_the_token()
    {
        using var directory = new TempDirectory();
        await using var server = await FarolHttpServer.StartAsync(fixture.Copy.Root, directory.PathOf("http"), Ct);
        var token = server.Token;
        var port = server.Url.Port;
        (string What, HttpStatusCode Status, Action<HttpRequestMessage> Change)[] requests =
        [
            ("another host", HttpStatusCode.Forbidden, r => r.Headers.Host = $"farol.example:{port}"),
            ("another port", HttpStatusCode.Forbidden, r => r.Headers.Host = $"localhost:{port + 1}"),
            ("no port", HttpStatusCode.Forbidden, r => r.Headers.Host = "localhost"),
            ("another host, no token", HttpStatusCode.Forbidden, r => { r.Headers.Host = $"farol.example:{port}"; r.Headers.Authorization = null; }),
            ("an origin", HttpStatusCode.Forbidden, r => r.Headers.Add("Origin", "https://farol.example")),
            ("its own origin", HttpStatusCode.Forbidden, r => r.Headers.Add("Origin", $"http://localhost:{port}")),
            ("a null origin, no token", HttpStatusCode.Forbidden, r => { r.Headers.Add("Origin", "null"); r.Headers.Authorization = null; }),
            ("a preflight", HttpStatusCode.Forbidden, r =>
            {
                r.Method = HttpMethod.Options;
                r.Headers.Authorization = null;
                r.Headers.Add("Origin", "https://farol.example");
                r.Headers.Add("Access-Control-Request-Method", "POST");
            }),
            ("no token", HttpStatusCode.Unauthorized, r => r.Headers.Authorization = null),
            ("a wrong token", HttpStatusCode.Unauthorized, r => r.Headers.Authorization = new("Bearer", token[..^1] + (token[^1] == 'A' ? 'B' : 'A'))),
            ("part of the token", HttpStatusCode.Unauthorized, r => r.Headers.Authorization = new("Bearer", token[..^1])),
            ("another scheme", HttpStatusCode.Unauthorized, r => r.Headers.Authorization = new("Basic", token)),
            ("the token in the query only", HttpStatusCode.Unauthorized, r =>
            {
                r.Headers.Authorization = null;
                r.RequestUri = new Uri($"{server.Url}?access_token={token}&token={token}");
            }),
            ("no token, another path", HttpStatusCode.Unauthorized, r => { r.Headers.Authorization = null; r.RequestUri = new Uri(server.Url, "/nothing"); }),
            ("the token", HttpStatusCode.OK, _ => { }),
        ];

        using var http = new HttpClient();
        foreach (var (what, status, change) in requests)
        {
            using var request = Initialize(server.Url, token);
            change(request);
            using var response = await http.SendAsync(request, Ct);
            Assert.True(status == response.StatusCode, $"{what}: {(int)response.StatusCode}");
            Assert.DoesNotContain(response.Headers.Concat(response.Content.Headers), h => h.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(token, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
    }

    private static HttpRequestMessage Initialize(Uri url, string token)
    {
        var message = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"raw","version":"1"}}}""";
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(message, Encoding.UTF8, "application/json") };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Authorization = new("Bearer", token);
        return request;
    }

    [Fact]
    public async Task AC145_farol_does_not_start_when_told_to_listen_elsewhere_or_with_a_weak_token()
    {
        using var directory = new TempDirectory();
        string[] http = ["--http", "--http-port", "0", "--Farol:HttpDirectory", directory.PathOf("http"), "--root", fixture.Copy.Root, "--autoload", "false"];
        (string Says, Dictionary<string, string>? Environment, string[] Arguments)[] starts =
        [
            ("ASPNETCORE_URLS", new() { ["ASPNETCORE_URLS"] = "http://0.0.0.0:5000" }, http),
            ("ASPNETCORE_HTTP_PORTS", new() { ["ASPNETCORE_HTTP_PORTS"] = "8080" }, http),
            ("--urls", null, [.. http, "--urls", "http://127.0.0.1:5000"]),
            ("Kestrel:Endpoints:Any", new() { ["Kestrel__Endpoints__Any__Url"] = "http://*:5000" }, http),
            ("at least 32", new() { ["Farol__HttpToken"] = "short-secret" }, http),
            ("a space", new() { ["Farol__HttpToken"] = $"{OwnToken} {OwnToken}" }, http),
            ("on the command line", null, [.. http, "--Farol:HttpToken", OwnToken]),
            ("0 to 65535", null, [.. http, "--http-port", "70000"]),
            ("stdio or http", null, [.. http, "--Farol:Transport", "https"]),
        ];

        await Task.WhenAll(starts.Select(async start =>
        {
            var (exitCode, output) = await FarolHttpServer.RunAsync(start.Environment, Ct, start.Arguments);
            Assert.True(exitCode == 1, $"{start.Says}: exit {exitCode}, {output}");
            Assert.Contains(start.Says, output, StringComparison.Ordinal);
            Assert.DoesNotContain("short-secret", output, StringComparison.Ordinal);
            Assert.DoesNotContain(OwnToken, output, StringComparison.Ordinal);
        }));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public async Task AC145_a_port_in_use_on_either_address_is_named(string address)
    {
        Assert.SkipUnless(Socket.OSSupportsIPv6 || address != "::1", "This machine has no IPv6.");
        using var directory = new TempDirectory();
        using var taken = new TcpListener(IPAddress.Parse(address), 0);
        taken.Start();
        var port = ((IPEndPoint)taken.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);

        var (exitCode, output) = await FarolHttpServer.RunAsync(null, Ct,
            "--http", "--http-port", port, "--Farol:HttpDirectory", directory.PathOf("http"), "--root", fixture.Copy.Root, "--autoload", "false");

        Assert.Equal(1, exitCode);
        Assert.Contains($"Port {port} is in use on {address}", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC146_the_generated_token_is_the_users_alone_is_reused_and_is_never_logged()
    {
        using var directory = new TempDirectory();
        var http = directory.PathOf("http");
        var verbose = new Dictionary<string, string>
        {
            ["Logging__LogLevel__Default"] = "Trace",
            ["Logging__LogLevel__Microsoft"] = "Trace",
            ["Logging__LogLevel__Microsoft.AspNetCore"] = "Trace",
            ["Logging__Console__LogLevel__Default"] = "Trace",
            ["Logging__Console__LogLevel__Microsoft.AspNetCore.Hosting.Diagnostics"] = "Trace",
        };
        string token;
        await using (var first = await FarolHttpServer.StartAsync(fixture.Copy.Root, http + Path.DirectorySeparatorChar, Ct, verbose))
        {
            AssertPrivateDirectory(http);
            token = first.Token;
            Assert.Matches("^[A-Za-z0-9_-]{43}$", token);
            AssertPrivate(Path.Combine(http, "token"));

            using var client = first.Client();
            using var request = Initialize(new Uri($"{first.Url}?token={token}"), token);
            using var response = await client.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await Task.Delay(500, Ct);
            Assert.Contains("Farol serves MCP at", first.Log, StringComparison.Ordinal);
            Assert.DoesNotContain(token, first.Log, StringComparison.Ordinal);
        }

        await using (var second = await FarolHttpServer.StartAsync(fixture.Copy.Root, http, Ct))
        {
            Assert.Equal(token, second.Token);
        }

        File.Delete(Path.Combine(http, "token"));
        await using var third = await FarolHttpServer.StartAsync(fixture.Copy.Root, http, Ct);
        Assert.NotEqual(token, third.Token);
    }

    private static void AssertPrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.True(new DirectoryInfo(path).GetAccessControl().AreAccessRulesProtected);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(path));
        }
    }

    private static void AssertPrivate(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            AssertOnlyTheUser(path);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    [SupportedOSPlatform("windows")]
    private static void AssertOnlyTheUser(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileInfo(path).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var rule = Assert.IsType<FileSystemAccessRule>(Assert.Single(security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<AuthorizationRule>()));
        Assert.Equal((identity.User, AccessControlType.Allow), (rule.IdentityReference, rule.AccessControlType));
    }

    [Fact]
    public async Task AC146_a_configured_token_is_used_and_not_written()
    {
        using var directory = new TempDirectory();
        var http = directory.PathOf("http");
        await using var server = await FarolHttpServer.StartAsync(fixture.Copy.Root, http, Ct, new Dictionary<string, string> { ["Farol__HttpToken"] = OwnToken });

        using var client = server.Client(OwnToken);
        using var request = Initialize(server.Url, OwnToken);
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(File.Exists(Path.Combine(http, "token")));
        Assert.DoesNotContain(OwnToken, server.Log, StringComparison.Ordinal);
    }

    /// <summary>A build runs the repository's code: it must not find the token, however its variable was written.</summary>
    [Theory]
    [InlineData("Farol__HttpToken")]
    [InlineData("FAROL__HTTPTOKEN")]
    [InlineData("DOTNET_Farol__HttpToken")]
    public async Task AC146_a_build_does_not_inherit_the_configured_token(string variable)
    {
        using var directory = new TempDirectory();
        using var copy = FixtureCopy.Create(TestPaths.ModernDirectory);
        await FixtureRestore.EnsureRestoredAsync(copy.PathOf("Modern.slnx"), Ct);
        var seen = directory.PathOf("seen.txt");
        await File.WriteAllTextAsync(copy.PathOf("src", "Modern.Core", "Directory.Build.targets"), $"""
            <Project>
              <Target Name="TellEnvironment" AfterTargets="Build">
                <WriteLinesToFile File="{seen}" Lines="control=$(FAROL_TEST_CONTROL) token=$({variable})" Overwrite="true" />
              </Target>
            </Project>
            """, Ct);
        await using var server = await FarolHttpServer.StartAsync(copy.Root, directory.PathOf("http"), Ct,
            new Dictionary<string, string> { [variable] = OwnToken, ["FAROL_TEST_CONTROL"] = "inherited" });
        using var client = new RawHttpMcpClient(server, modern: true, OwnToken);

        await client.ResultAsync("tools/call", RawMcpClient.Call("dotnet_build", new JsonObject { ["project"] = "Modern.Core" }), Ct, declaresTasks: false);

        Assert.Equal("control=inherited token=", (await File.ReadAllTextAsync(seen, Ct)).Trim());
    }

    [Fact]
    public async Task AC147_the_url_file_lives_as_long_as_its_server()
    {
        using var directory = new TempDirectory();
        var http = directory.PathOf("http");
        string left;
        await using (var killed = await FarolHttpServer.StartAsync(fixture.Copy.Root, http, Ct))
        {
            left = killed.UrlFile;
            Assert.Equal([$"http://127.0.0.1:{killed.Url.Port}/mcp", $"{killed.ProcessId}"], File.ReadAllLines(left));
            killed.Kill();
        }

        Assert.True(File.Exists(left));
        await using var running = await FarolHttpServer.StartAsync(fixture.Copy.Root, http, Ct);
        await using var stopped = await FarolHttpServer.StartAsync(fixture.Copy.Root, http, Ct);
        Assert.False(File.Exists(left) && left != running.UrlFile && left != stopped.UrlFile, "the killed server's file is still there");
        Assert.True(File.Exists(running.UrlFile));

        // With a session's stream open, which must not hold the server back.
        using var client = new RawHttpMcpClient(stopped, modern: false);
        await client.InitializeAsync(Ct);
        using var stream = await client.ListenAsync(Ct);
        using var modern = new RawHttpMcpClient(stopped, modern: true);
        using var listen = await modern.OpenAsync(
            "subscriptions/listen", new JsonObject { ["notifications"] = new JsonObject { ["taskIds"] = new JsonArray("0123456789abcdef0123456789abcdef") } }, Ct);
        await listen.NextAsync(Ct);
        var clock = Stopwatch.StartNew();
        Assert.SkipUnless(await stopped.StopAsync(Ct), "This run has no console to stop the server from.");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"The open streams held the server {clock.Elapsed}.");
        Assert.False(File.Exists(stopped.UrlFile), stopped.Log);
    }
}
