using System.Runtime.Loader;
using Atheriz.Core;
using Atheriz.Core.Network;

namespace Atheriz.Server.Hosting;

internal static class ConfiguredProtocols
{
    internal static void Register(object app, AtherizSettings settings)
    {
        foreach (var name in (settings.NetworkProtocols ?? []).Distinct(StringComparer.Ordinal))
        {
            if (name is "Atheriz.Core.Network.WebSocketProtocol" or "Atheriz.Core.Network.TelnetProtocol") continue;
            try
            {
                var type = Type.GetType(name) ?? AssemblyLoadContext.All.SelectMany(context => context.Assemblies)
                    .Select(assembly => assembly.GetType(name)).FirstOrDefault(candidate => candidate is not null);
                if (type is null || type.IsAbstract || !typeof(BaseProtocol).IsAssignableFrom(type))
                {
                    AtherizLogger.LogError($"Failed to register protocol {name}: type not found or not a BaseProtocol");
                    continue;
                }
                if (Activator.CreateInstance(type) is BaseProtocol protocol)
                {
                    protocol.Setup(app);
                    AtherizLogger.LogInformation($"Registered network protocol: {type.Name}");
                }
            }
            catch (Exception ex) { AtherizLogger.LogError($"Failed to register protocol {name}: {ex.Message}"); }
        }
    }
}
