using System.Globalization;
using Jellyfin.Plugin.RemoteAccess.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.RemoteAccess;

/// <summary>
/// Punto di ingresso del plugin "Remote Access Wizard".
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
        "Configura l'accesso a Jellyfin da Internet con il minimo intervento: diagnosi di rete, port forwarding automatico, DDNS e certificati.";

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
