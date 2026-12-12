using System.Text.Json.Nodes;
using Atheriz.Core.Commands;
using Atheriz.Core.Objects;
using telnet_cs.Protocol;

namespace Atheriz.Core.Network;

internal interface IGmcpWriter
{
    bool Enabled { get; }
    Task SendAsync(byte[] body);
}

internal sealed record TelnetFeatures(bool Echo, bool Commands, bool Map, bool Visible);

public partial class TelnetConnection
{
    private const string MapModule = "Atheriz.Map";
    private const string CommandsModule = "Atheriz.Commands";
    private const string CommandEchoModule = "Atheriz.CommandEcho";
    private static readonly byte[] LoginEchoPolicy = MudProtocol.GmcpEncodeData(CommandEchoModule + ".Hide", new[] { "connect" });
    private static readonly byte[] ClearEchoPolicy = MudProtocol.GmcpEncodeData(CommandEchoModule + ".Hide", Array.Empty<string>());
    private readonly Lock _gmcpLock = new();
    private bool _supportsCommandEcho;
    private bool _supportsCommands;
    private string[]? _lastCommandList;
    private bool _supportsMap;
    private bool _mapVisible;
    private byte[]? _mapFrame;

    internal TelnetFeatures Features
    {
        get { lock (_gmcpLock) return new(_supportsCommandEcho, _supportsCommands, _supportsMap, _mapVisible); }
        set
        {
            lock (_gmcpLock)
                (_supportsCommandEcho, _supportsCommands, _supportsMap, _mapVisible) = value;
        }
    }

    internal bool Writing => Volatile.Read(ref _inflight) != 0;

    internal void ReceiveAtherizGmcp(string package, JsonNode? value)
    {
        if (package is "Core.Supports.Set" or "Core.Supports.Add" or "Core.Supports.Remove" or MapModule + ".Size" or MapModule + ".Reader")
        {
            EnqueueInput((_, _, _) =>
            {
                lock (_gmcpLock) ApplyAtherizGmcp(package, value);
                if (package.StartsWith("Core.Supports.", StringComparison.Ordinal)) RefreshCommandList();
            }, [], []);
        }
    }

    private void ApplyAtherizGmcp(string package, JsonNode? value)
    {
        if (Writer is not IGmcpWriter writer || !writer.Enabled) return;
        if ((package is "Core.Supports.Set" or "Core.Supports.Add" or "Core.Supports.Remove") && value is JsonArray modules)
        {
            bool hadCommandEcho = _supportsCommandEcho;
            _supportsCommandEcho = UpdateGmcpSupport(package, modules, CommandEchoModule, hadCommandEcho);
            if (_supportsCommandEcho != hadCommandEcho) SendGmcpBody(_supportsCommandEcho ? LoginEchoPolicy : ClearEchoPolicy);

            bool hadCommands = _supportsCommands;
            _supportsCommands = UpdateGmcpSupport(package, modules, CommandsModule, hadCommands);
            if (package == "Core.Supports.Set" || hadCommands != _supportsCommands) _lastCommandList = null;
            if (hadCommands && !_supportsCommands) SendGmcpBody(MudProtocol.GmcpEncodeData(CommandsModule + ".List", Array.Empty<string>()));

            bool hadMap = _supportsMap;
            _supportsMap = UpdateGmcpSupport(package, modules, MapModule, hadMap);
            if (hadMap && !_supportsMap) SendGmcpBody(MudProtocol.GmcpEncodeData(MapModule + ".Disable", new { }));
            if (!hadMap && _supportsMap && _mapVisible)
            {
                SendGmcpBody(MudProtocol.GmcpEncodeData(MapModule + ".Enable", new { }));
                if (_mapFrame is not null) SendGmcpBody(_mapFrame);
            }
            return;
        }

        if (!_supportsMap || value is not JsonObject payload) return;
        if (package == MapModule + ".Size" && payload["cols"] is JsonValue cols && cols.TryGetValue<int>(out int width)
            && payload["rows"] is JsonValue rows && rows.TryGetValue<int>(out int height))
        {
            new InputFuncs().MapSize(this, [width, height], []);
        }
        else if (package == MapModule + ".Reader" && payload["enabled"] is JsonValue reader && reader.TryGetValue<bool>(out bool enabled))
        {
            Session.ScreenReader = enabled;
        }
    }

    private static bool UpdateGmcpSupport(string package, JsonArray modules, string module, bool supported)
    {
        string versionedName = module + " 1";
        bool hasVersion = modules.Any(entry => entry is JsonValue item && item.TryGetValue<string>(out var name) && name == versionedName);
        return package switch
        {
            "Core.Supports.Set" => hasVersion,
            "Core.Supports.Add" => supported || hasVersion,
            _ => supported && !hasVersion
                && !modules.Any(entry => entry is JsonValue item && item.TryGetValue<string>(out var name) && name == module),
        };
    }

    internal void RefreshCommandList()
    {
        lock (_gmcpLock)
        {
            if (!_supportsCommands || Writer is not IGmcpWriter writer || !writer.Enabled) return;
        }

        GameObject? puppet;
        bool choosingCharacter;
        lock (Session.Lock)
        {
            if (Session.Closed) return;
            puppet = Session.Puppet;
            choosingCharacter = puppet is null && Session.Account is not null;
        }

        IEnumerable<Command> commands = choosingCharacter
            ? []
            : puppet is null
                ? CommandRegistry.UnloggedIn.GetAll().Where(CommandDispatcher.IsUnloggedInEnabled)
                : CommandRegistry.LoggedIn.GetAll().Concat(CommandHelpers.LocalVerbSets(puppet).SelectMany(set => set.GetAll()));
        var caller = puppet is null ? (IMessageTarget)this : puppet;
        string[] names = [.. commands
            .Where(command => !command.Hide && command.Access(caller))
            .Select(command => command.Key)
            .Where(key => key.Length is > 0 and <= 64 && key.All(c => char.IsLetterOrDigit(c) || c == '_'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Take(2048)];

        lock (_gmcpLock)
        {
            if (_supportsCommands && !(_lastCommandList?.SequenceEqual(names) ?? false)
                && SendGmcpBody(MudProtocol.GmcpEncodeData(CommandsModule + ".List", names), commandList: true))
            {
                _lastCommandList = names;
            }
        }
    }

    private bool TrySendMapCommand(string command, List<object?>? args)
    {
        string? suffix = command switch
        {
            "map_enable" => "Enable",
            "map_disable" => "Disable",
            "map" => "Frame",
            "pos" => "Position",
            "legend" => "Legend",
            "background" => "Background",
            "unbackground" => "Unbackground",
            "get_map_size" => "GetSize",
            _ => null,
        };
        if (suffix is null) return false;
        if (Writer is not IGmcpWriter writer) return true;
        object? first = args?.FirstOrDefault();
        object? payload = suffix switch
        {
            "Frame" => first,
            "Position" when args?.Count > 1 => new { pos = first, symbol = args[1] },
            "Position" => new { pos = first },
            "Legend" when first is System.Collections.IDictionary => first,
            "Legend" => new { legend = first },
            "Background" => new { background = first },
            _ => new { },
        };
        var body = MudProtocol.GmcpEncodeData(MapModule + "." + suffix, payload);
        lock (_gmcpLock)
        {
            if (suffix == "Enable") _mapVisible = true;
            if (suffix == "Disable") _mapVisible = false;
            if (suffix == "Frame" && body.Length + 5 <= _settings.TelnetMaxPendingBytes) _mapFrame = body;
            if (_supportsMap && writer.Enabled) SendGmcpBody(body);
        }
        return true;
    }

    private bool SendGmcpBody(byte[] body, bool commandList = false)
    {
        int bytes = body.Length + 5;
        if (bytes > _settings.TelnetMaxPendingBytes || !_limiter.TryReserve(bytes)) return false;
        if (!IsOnLoopThread())
        {
            // Losing the login snapshot leaves hints empty. Keep it behind earlier writes and within the limiter's byte and send budgets.
            return EnqueueOffloop(new WriteOp(WriteKind.Gmcp, "", 0, 0, bytes, body), useLimiterOnly: commandList);
        }
        WriteGmcpAsync(body, bytes).GetAwaiter().GetResult();
        return true;
    }

    private async Task WriteGmcpAsync(byte[] body, int bytes)
    {
        try
        {
            if (Writer is IGmcpWriter writer)
            {
                await writer.SendAsync(body).ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException) { }
        catch (IOException)
        {
            Close();
        }
        finally
        {
            _limiter.ReleaseSync(bytes);
        }
    }
}
