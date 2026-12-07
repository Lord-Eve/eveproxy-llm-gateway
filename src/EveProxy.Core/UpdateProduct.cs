namespace EveProxy.Core;

// The names a release's packages and programs carry: `{Name}-{version}-win-x64*.zip` holding `{Name}.exe` and
// `{Name}.Updater.exe`. Releases up to the rename bridge (up to 1.2.3) use the legacy DeepSeekDesktop names; later releases use
// EveProxy only. Installed builds up to 1.2.2 recognize only legacy-named releases, so the bridge release (the last
// one with legacy names) is the newest version they are offered; it recognizes both, and updates to the latest.
public sealed record UpdateProduct(string Name)
{
    public static readonly UpdateProduct EveProxy = new("EveProxy");
    public static readonly UpdateProduct Legacy = new("DeepSeekDesktop");

    // The names this build itself is published and installed under.
    public static UpdateProduct Current => EveProxy;

    // Every release naming this build can install, preferred first. Legacy stays: an installation that the bridge
    // left holds DeepSeekDesktop.exe, which installing this build replaces (UpdatePackage.InstallAsync).
    public static readonly IReadOnlyList<UpdateProduct> Known = [EveProxy, Legacy];

    public string Executable => Name + ".exe";
    public string Updater => Name + ".Updater.exe";
    public string Package(Version version) => $"{Name}-{version}-win-x64";
}
