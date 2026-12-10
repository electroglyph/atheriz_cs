using System.Text.Json.Nodes;
using telnet_cs.Protocol;

namespace Atheriz.Core.Network;

public partial class TelnetConnection
{
    private const string MapModule = "Atheriz.Map";
    private readonly Lock _mapLock = new();
    private bool _supportsMap;
    private bool _mapVisible;
    private byte[]? _mapFrame;

    internal void ReceiveMapGmcp(string package, JsonNode? value)
    {
        if (package is "Core.Supports.Set" or "Core.Supports.Add" or "Core.Supports.Remove" or MapModule + ".Size" or MapModule + ".Reader")
        {
            EnqueueInput((_, _, _) =>
            {
                lock (_mapLock) ApplyMapGmcp(package, value);
            }, [], []);
        }
    }

    private void ApplyMapGmcp(string package, JsonNode? value)
    {
        if (Writer is not TelnetCsWriter writer || !writer.Session.GmcpEnabled) return;
        if ((package is "Core.Supports.Set" or "Core.Supports.Add" or "Core.Supports.Remove") && value is JsonArray modules)
        {
            bool hasVersion = modules.Any(entry => entry is JsonValue item && item.TryGetValue<string>(out var name) && name == MapModule + " 1");
            bool removesModule = modules.Any(entry => entry is JsonValue item && item.TryGetValue<string>(out var name) && (name == MapModule || name == MapModule + " 1"));
            bool hadMap = _supportsMap;
            _supportsMap = package switch
            {
                "Core.Supports.Set" => hasVersion,
                "Core.Supports.Add" => hadMap || hasVersion,
                _ => hadMap && !removesModule,
            };
            if (hadMap && !_supportsMap) SendMapBody(MudProtocol.GmcpEncodeData(MapModule + ".Disable", new { }));
            if (!hadMap && _supportsMap && _mapVisible)
            {
                SendMapBody(MudProtocol.GmcpEncodeData(MapModule + ".Enable", new { }));
                if (_mapFrame is not null) SendMapBody(_mapFrame);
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
        if (Writer is not TelnetCsWriter writer) return true;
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
        lock (_mapLock)
        {
            if (suffix == "Enable") _mapVisible = true;
            if (suffix == "Disable") _mapVisible = false;
            if (suffix == "Frame" && body.Length + 5 <= _settings.TelnetMaxPendingBytes) _mapFrame = body;
            if (_supportsMap && writer.Session.GmcpEnabled) SendMapBody(body);
        }
        return true;
    }

    private void SendMapBody(byte[] body)
    {
        int bytes = body.Length + 5;
        if (bytes > _settings.TelnetMaxPendingBytes || !_limiter.TryReserve(bytes)) return;
        if (IsOnLoopThread()) WriteMapGmcpAsync(body, bytes).GetAwaiter().GetResult();
        else EnqueueOffloop(new WriteOp(WriteKind.Gmcp, "", 0, 0, bytes, body));
    }

    private async Task WriteMapGmcpAsync(byte[] body, int bytes)
    {
        try
        {
            if (Writer is TelnetCsWriter writer)
            {
                await writer.WriteAsync(static async (session, payload, token) =>
                {
                    await session.SendGmcpAsync(payload, token).ConfigureAwait(false);
                }, body).ConfigureAwait(false);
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
