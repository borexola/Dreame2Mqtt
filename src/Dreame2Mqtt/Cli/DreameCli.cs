using Dreame2Mqtt.Cloud;
using Dreame2Mqtt.Core;
using Dreame2Mqtt.Miio;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Cli;

/// <summary>The command line: <c>serve</c> runs the bridge, the rest are tools for setting up and looking.</summary>
public static class DreameCli
{
    private const string Usage = """
        dreame2mqtt: Dreame robot vacuums on the local network, for Home Assistant over MQTT

        Usage: dreame2mqtt <command> [options]

          serve                 Run the bridge (the default)
          discover              List the miIO devices that answer on this network
          info                  Ask a robot who it is
          probe                 Read every known property and show what this model has
          get <s.p> [...]       Read properties, such as 2.1 3.1
          set <s.p> <value>     Write a property
          action <s.a> [p=v]    Call an action, such as 7.1 to make the robot say where it is
          map-probe             Ask the robot for its map and report what comes back
          health                Exit 0 when the running bridge is healthy (for Docker)
          simulate              Be a pretend robot on UDP 54321, for trying the bridge without one
          simulate --cloud      Be a pretend robot that connects to the cloud stand-in instead
          cloud-listen          Run only the cloud stand-in and write down what robots say to it.
                                Sends no commands: no robot moves
          version               Print the version

        Robot options for info, probe, get, set, action and map-probe:
          --host <address>      The robot's address
          --token <hex>         Its 32 character token. Better: set DREAME_TOKEN, or --token-file
          --token-file <path>   A file holding the token
          --robot <n>           Use robot number n of the configuration (default 1)

        Other options:
          --subnet <cidr>       discover: also try every address of this subnet (repeatable)
          --wait <seconds>      discover: how long to listen (default 4)
          --all                 probe: include the properties the bridge never polls
          --json                probe, discover: print JSON
          --http-port <port>    serve, health: the status page's port (default 8757)
          --bind <address>      simulate: the address to listen on (default 127.0.0.1)
          --port <port>         cloud-listen: the port to listen on (default 19973). simulate: the robot's or the broker's port
          --certificate <path>  cloud-listen: PEM file with the certificate and its intermediate
          --key <path>          cloud-listen: PEM file with the certificate's key
          --out <path>          cloud-listen: the file to write to (default cloud-listen.jsonl in the data folder)
          --read                cloud-listen: also read a few state properties once from each robot
          --host <address>      simulate --cloud: where the cloud stand-in is (default 127.0.0.1)
          --ca <path>           simulate --cloud: PEM file with the only root to trust
          --verbose             Show every packet exchanged with the robot (never the token)

        A robot only answers hosts on its own subnet. The bridge is configured
        with DREAME_* environment variables or the app options; see docs/SETUP.md.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        var arguments = new Arguments(args);
        var command = arguments.Positional.Count > 0 ? arguments.Positional[0] : "serve";

        if (arguments.Has("help") || command is "help" or "-h")
        {
            Console.WriteLine(Usage);
            return 0;
        }

        if (command == "version")
        {
            Console.WriteLine(AppVersion.Current);
            return 0;
        }

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
            System.Runtime.InteropServices.PosixSignal.SIGTERM,
            context =>
            {
                context.Cancel = true;
                stop.Cancel();
            });

        try
        {
            DotEnv.Load(".env");
            if (command == "simulate")
            {
                // Needs no settings, and must not trip over a half-filled .env.
                return await DiagnosticCommands.SimulateAsync(arguments, stop.Token).ConfigureAwait(false);
            }

            BridgeOptions options;
            try
            {
                options = BridgeOptions.Load();
            }
            catch (OptionsException) when (command is "discover" or "health"
                || (command is "info" or "probe" or "get" or "set" or "action" && arguments.Has("host")))
            {
                // Discovery, health and explicit robot commands don't need configured robots.
                options = new BridgeOptions();
            }

            if (arguments.Value("http-port") is { } port)
            {
                options = options with { HttpPort = int.Parse(port, System.Globalization.CultureInfo.InvariantCulture) };
            }

            if (command == "serve" && !options.OfflineOnly && options.CloudListen != CloudListenMode.Off)
            {
                command = "cloud-listen";
            }

            using var loggers = LoggerFactory.Create(builder => builder
                .SetMinimumLevel(command == "serve" ? options.LogLevel : arguments.Has("verbose") ? LogLevel.Trace : LogLevel.Warning)
                // The web server's request log is noise next to the bridge's own lines.
                .AddFilter("Microsoft", LogLevel.Warning)
                .AddSimpleConsole(console =>
                {
                    console.SingleLine = true;
                    console.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
                    console.IncludeScopes = false;
                }));

            return command switch
            {
                "serve" => await ServeCommand.RunAsync(options, loggers, stop.Token).ConfigureAwait(false),
                "discover" => await DiagnosticCommands.DiscoverAsync(arguments, options, stop.Token).ConfigureAwait(false),
                "info" => await DiagnosticCommands.InfoAsync(arguments, options, loggers, stop.Token).ConfigureAwait(false),
                "probe" => await DiagnosticCommands.ProbeAsync(arguments, options, loggers, stop.Token).ConfigureAwait(false),
                "get" => await DiagnosticCommands.GetAsync(arguments, options, loggers, stop.Token).ConfigureAwait(false),
                "set" => await DiagnosticCommands.SetAsync(arguments, options, loggers, stop.Token).ConfigureAwait(false),
                "action" => await DiagnosticCommands.ActionAsync(arguments, options, loggers, stop.Token).ConfigureAwait(false),
                "map-probe" => await DiagnosticCommands.MapProbeAsync(arguments, options, loggers, stop.Token).ConfigureAwait(false),
                "cloud-listen" => await DiagnosticCommands.CloudListenAsync(arguments, options, loggers, stop.Token).ConfigureAwait(false),
                "health" => await DiagnosticCommands.HealthAsync(options, stop.Token).ConfigureAwait(false),
                _ => Unknown(command),
            };
        }
        catch (OptionsException ex)
        {
            Console.Error.WriteLine($"Configuration: {ex.Message}");
            return 2;
        }
        catch (CloudCertificateException ex)
        {
            Console.Error.WriteLine($"Certificate: {ex.Message}");
            return 2;
        }
        catch (MiioException ex)
        {
            Console.Error.WriteLine($"Robot: {ex.Message}");
            return 1;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'.");
        Console.Error.WriteLine(Usage);
        return 2;
    }
}

/// <summary>Arguments split into words and <c>--name value</c> options. A name may repeat.</summary>
public sealed class Arguments
{
    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal) { "all", "json", "help", "verbose", "cloud", "read" };

    private readonly Dictionary<string, List<string>> _options = new(StringComparer.Ordinal);

    public Arguments(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                Positional.Add(arg);
                continue;
            }

            var name = arg[2..];
            string value;
            var equals = name.IndexOf('=');
            if (equals >= 0)
            {
                value = name[(equals + 1)..];
                name = name[..equals];
            }
            else if (Flags.Contains(name))
            {
                value = "true";
            }
            else if (i + 1 < args.Length)
            {
                value = args[++i];
            }
            else
            {
                throw new ArgumentException($"--{name} needs a value");
            }

            if (!_options.TryGetValue(name, out var list))
            {
                _options[name] = list = [];
            }

            list.Add(value);
        }
    }

    public List<string> Positional { get; } = [];

    public bool Has(string name) => _options.ContainsKey(name);

    public string? Value(string name) => _options.TryGetValue(name, out var list) ? list[^1] : null;

    public IReadOnlyList<string> Values(string name) => _options.TryGetValue(name, out var list) ? list : [];
}

/// <summary>Reads KEY=VALUE lines into the environment, for <c>dotnet run</c> and docker-less use. Set variables win.</summary>
public static class DotEnv
{
    public static void Load(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            var equals = line.IndexOf('=');
            if (line.Length == 0 || line[0] == '#' || equals <= 0)
            {
                continue;
            }

            var key = line[..equals].Trim();
            var value = line[(equals + 1)..].Trim();
            if (value.Length >= 2 && value[0] == value[^1] && value[0] is '"' or '\'')
            {
                value = value[1..^1];
            }

            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
            {
                Environment.SetEnvironmentVariable(key, value);
            }
        }
    }
}
