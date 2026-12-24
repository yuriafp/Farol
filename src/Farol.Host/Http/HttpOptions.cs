using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;

namespace Farol.Host.Http;

/// <summary>A reason not to start, told to whoever starts Farol.</summary>
internal sealed class StartupException(string message) : Exception(message);

/// <summary>
/// The HTTP transport's settings (spec 006, 0.8.0): <c>--http</c>, <c>--http-port</c> and <c>Farol:HttpToken</c>.
/// </summary>
internal sealed record HttpOptions(int Port, string? Token, string Directory)
{
    public const int DefaultPort = 7400;
    public const string Path = "/mcp";
    private const int MinimumTokenLength = 32;

    // Where ASP.NET Core reads an address to listen on: --urls, ASPNETCORE_URLS, ASPNETCORE_HTTP_PORTS and the like.
    private static readonly string[] AddressKeys = ["urls", "http_ports", "https_ports"];

    public static string DefaultDirectory { get; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "Farol", "http");

    /// <summary>Whether the configuration asks for HTTP rather than stdio.</summary>
    public static bool IsRequested(IConfiguration configuration) => configuration[$"{HostConfiguration.Section}:Transport"] switch
    {
        null or "" => false,
        var t when t.Equals("stdio", StringComparison.OrdinalIgnoreCase) => false,
        var t when t.Equals("http", StringComparison.OrdinalIgnoreCase) => true,
        var t => throw new StartupException($"Farol:Transport is '{t}'; it is stdio or http."),
    };

    /// <summary>Reads the settings, and refuses any other way to say where to listen.</summary>
    public static HttpOptions Read(IConfiguration configuration)
    {
        if (AddressKeys.FirstOrDefault(k => !string.IsNullOrEmpty(configuration[k])) is { } key)
        {
            throw new StartupException(
                $"Farol listens on this machine's loopback addresses only, and '{key}' (--{key}, or ASPNETCORE_{key.ToUpperInvariant()} in the environment) asks for others: '{configuration[key]}'. Remove it, and choose the port with --http-port.");
        }

        if (configuration.GetSection("Kestrel:Endpoints").GetChildren().FirstOrDefault() is { } endpoint)
        {
            throw new StartupException(
                $"Farol listens on this machine's loopback addresses only, and the configuration has a Kestrel endpoint, '{endpoint.Path}'. Remove it, and choose the port with --http-port.");
        }

        var port = DefaultPort;
        if (configuration[$"{HostConfiguration.Section}:HttpPort"] is { Length: > 0 } value
            && !(int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port <= ushort.MaxValue))
        {
            throw new StartupException($"--http-port is '{value}'; it is a number from 0 to 65535, where 0 picks a free port.");
        }

        var token = configuration[$"{HostConfiguration.Section}:HttpToken"];
        if (token is not null)
        {
            if (configuration is IConfigurationRoot root
                && root.Providers.OfType<CommandLineConfigurationProvider>().Any(p => p.TryGet($"{HostConfiguration.Section}:HttpToken", out _)))
            {
                throw new StartupException("Farol:HttpToken was given on the command line, which other users of this machine can read. Set Farol__HttpToken in the environment instead, or let Farol generate the token.");
            }

            Check(token, "Farol:HttpToken");
        }

        var directory = configuration[$"{HostConfiguration.Section}:HttpDirectory"] is { Length: > 0 } d
            ? System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(d))
            : DefaultDirectory;
        return new HttpOptions(port, token, directory);
    }

    /// <summary>Refuses a token too short to be safe, or that no header can carry; the message never quotes it.</summary>
    public static void Check(string token, string source)
    {
        if (token.Length < MinimumTokenLength)
        {
            throw new StartupException($"{source} has {token.Length} characters; it needs at least {MinimumTokenLength}.");
        }

        if (token.Any(c => c is <= ' ' or > '~'))
        {
            throw new StartupException($"{source} has a space or a character outside ASCII, which the Authorization header cannot carry.");
        }
    }
}
