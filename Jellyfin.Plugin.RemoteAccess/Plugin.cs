using System.Globalization;
using Jellyfin.Plugin.RemoteAccess.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.RemoteAccess;

/// <summary>
/// Entry point of the "Remote Access Wizard" plugin.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Remote Access Wizard";

    public override Guid Id => Guid.Parse("44ab7aab-958d-479a-b235-4c27021c605d");

    public override string Description =>
        "Makes Jellyfin reachable from the Internet with minimal setup: network diagnostics, automatic port forwarding, DDNS and certificates.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}.Configuration.configPage.html",
                    GetType().Namespace)
            }
        ];
    }
}
