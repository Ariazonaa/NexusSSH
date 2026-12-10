using System.Runtime.InteropServices;
using NexusSSH.Core.Services;

namespace NexusSSH.Core.Tests;

/// <summary>
/// Die Linux-Fassung erkennt ihr Paket am Release (dann gibt es den Hinweis mit dem Link zur Release-Seite, kein Selbst-Update), und
/// das Selbst-Update unter Windows nimmt nie ein Linux-Paket für sich.
/// </summary>
public sealed class LinuxPackageTests
{
    private const string Repo = "Ariazonaa/NexusSSH";

    private static UpdateAsset Asset(string name, string tag = "v0.8.0", long size = 40_000_000, string repository = Repo, string scheme = "https")
        => new(name, size, new string('a', 64), new Uri($"{scheme}://github.com/{repository}/releases/download/{tag}/{name}"));

    private static readonly UpdateAsset Tarball = Asset("NexusSSH-0.8.0-linux-x64.tar.gz");
    private static readonly UpdateAsset Deb = Asset("nexusssh_0.8.0_amd64.deb");
    private static readonly UpdateAsset TarballArm64 = Asset("NexusSSH-0.8.0-linux-arm64.tar.gz");
    private static readonly UpdateAsset DebArm64 = Asset("nexusssh_0.8.0_arm64.deb");
    private static readonly UpdateAsset Rpm = Asset("nexusssh-0.8.0-1.x86_64.rpm");
    private static readonly UpdateAsset RpmArm64 = Asset("nexusssh-0.8.0-1.aarch64.rpm");
    private static readonly UpdateAsset Setup = Asset("NexusSSH-Setup-0.8.0.exe");
    private static readonly UpdateAsset SetupArm = Asset("NexusSSH-Setup-0.8.0-arm64.exe");

    private static UpdateInfo Update(params UpdateAsset[] assets)
        => new("0.8.0", "NexusSSH v0.8.0", $"https://github.com/{Repo}/releases/tag/v0.8.0") { Tag = "v0.8.0", Assets = assets };

    [Fact]
    public void The_linux_app_finds_its_tarball_deb_and_rpm_next_to_the_setup()
    {
        var release = Update(Setup, Tarball, TarballArm64, SetupArm, Deb, DebArm64, Rpm, RpmArm64);

        Assert.Equal([Tarball, Deb, Rpm], LinuxPackages.In(release, Repo, Architecture.X64));
        Assert.Equal([TarballArm64, DebArm64, RpmArm64], LinuxPackages.In(release, Repo, Architecture.Arm64));
    }

    [Fact]
    public void Only_packages_of_this_version_repository_tag_and_architecture_count()
    {
        Assert.Empty(LinuxPackages.In(Update(Setup, SetupArm), Repo, Architecture.X64));
        Assert.Empty(LinuxPackages.In(Update(Setup, SetupArm), Repo, Architecture.Arm64));
        Assert.Empty(LinuxPackages.In(Update(Tarball, Deb), Repo, Architecture.Arm64));
        Assert.Empty(LinuxPackages.In(Update(TarballArm64, DebArm64), Repo, Architecture.X64));
        Assert.Empty(LinuxPackages.In(Update(Tarball, Deb, TarballArm64, DebArm64), Repo, Architecture.Arm));
        Assert.Empty(LinuxPackages.In(Update(Tarball, Deb), "someone/else", Architecture.X64));
        Assert.Empty(LinuxPackages.In(Update(Tarball, Deb) with { Tag = string.Empty }, Repo, Architecture.X64));
        Assert.Empty(LinuxPackages.In(Update(Asset("NexusSSH-0.7.0-linux-x64.tar.gz"), Asset("nexusssh_0.7.0_amd64.deb")), Repo, Architecture.X64));
        Assert.Empty(LinuxPackages.In(Update(Asset("NexusSSH-0.7.0-linux-arm64.tar.gz"), Asset("nexusssh_0.7.0_arm64.deb")), Repo, Architecture.Arm64));
        Assert.Empty(LinuxPackages.In(Update(Asset("NexusSSH-0.8.0-linux-x64.tar.gz", tag: "v0.7.0")), Repo, Architecture.X64));
        Assert.Empty(LinuxPackages.In(Update(Asset("nexusssh_0.8.0_amd64.deb", repository: "someone/else")), Repo, Architecture.X64));
        Assert.Empty(LinuxPackages.In(Update(Asset("nexusssh_0.8.0_amd64.deb", scheme: "http")), Repo, Architecture.X64));
        Assert.Empty(LinuxPackages.In(Update(Asset("nexusssh_0.8.0_amd64.deb", size: UpdateSetup.MaxSize + 1)), Repo, Architecture.X64));
        Assert.Empty(LinuxPackages.In(Update(Asset("nexusssh_0.8.0_amd64.deb", size: 0)), Repo, Architecture.X64));
        Assert.Empty(LinuxPackages.In(Update(Tarball, Deb), string.Empty, Architecture.X64));
        Assert.Empty(LinuxPackages.In(Update(TarballArm64, DebArm64), string.Empty, Architecture.Arm64));
        Assert.Empty(LinuxPackages.In(Update(
            RpmArm64,
            Asset("nexusssh-0.7.0-1.x86_64.rpm"),
            Asset("other-0.8.0-1.x86_64.rpm"),
            Asset(Rpm.Name, tag: "v0.7.0")), Repo, Architecture.X64));
    }

    [Fact]
    public void A_parsed_github_release_separates_windows_and_linux_assets()
    {
        var sha = new string('b', 64);
        var json = $$"""
            {"tag_name":"v0.8.0","name":"NexusSSH v0.8.0","html_url":"https://github.com/{{Repo}}/releases/tag/v0.8.0","assets":[
              {"name":"NexusSSH-Setup-0.8.0.exe","size":31100102,"digest":"sha256:{{sha}}","browser_download_url":"https://github.com/{{Repo}}/releases/download/v0.8.0/NexusSSH-Setup-0.8.0.exe"},
              {"name":"NexusSSH-0.8.0-linux-x64.tar.gz","size":38200100,"digest":"sha256:{{sha}}","browser_download_url":"https://github.com/{{Repo}}/releases/download/v0.8.0/NexusSSH-0.8.0-linux-x64.tar.gz"},
              {"name":"nexusssh_0.8.0_amd64.deb","size":38300200,"digest":"sha256:{{sha}}","browser_download_url":"https://github.com/{{Repo}}/releases/download/v0.8.0/nexusssh_0.8.0_amd64.deb"},
              {"name":"NexusSSH-0.8.0-linux-arm64.tar.gz","size":37900100,"digest":"sha256:{{sha}}","browser_download_url":"https://github.com/{{Repo}}/releases/download/v0.8.0/NexusSSH-0.8.0-linux-arm64.tar.gz"},
              {"name":"nexusssh_0.8.0_arm64.deb","size":38000200,"digest":"sha256:{{sha}}","browser_download_url":"https://github.com/{{Repo}}/releases/download/v0.8.0/nexusssh_0.8.0_arm64.deb"}
            ]}
            """;

        var update = UpdateCheck.Parse(json, new Version(0, 7, 0));

        Assert.NotNull(update);
        Assert.Equal(["NexusSSH-0.8.0-linux-x64.tar.gz", "nexusssh_0.8.0_amd64.deb"], LinuxPackages.In(update!, Repo, Architecture.X64).Select(asset => asset.Name));
        Assert.Equal(["NexusSSH-0.8.0-linux-arm64.tar.gz", "nexusssh_0.8.0_arm64.deb"], LinuxPackages.In(update!, Repo, Architecture.Arm64).Select(asset => asset.Name));
        Assert.Equal("NexusSSH-Setup-0.8.0.exe", UpdateSetup.Choose(update!, Repo, Architecture.X64)?.Name);
    }

    [Fact]
    public void The_windows_self_update_never_takes_a_linux_package()
    {
        var linuxOnly = Update(Tarball, Deb, TarballArm64, DebArm64, Rpm, RpmArm64);
        Assert.Null(UpdateSetup.Choose(linuxOnly, Repo, Architecture.X64));
        Assert.Null(UpdateSetup.Choose(linuxOnly, Repo, Architecture.Arm64));
        Assert.Same(Setup, UpdateSetup.Choose(Update(Tarball, Deb, TarballArm64, DebArm64, Setup), Repo, Architecture.X64));
        Assert.Same(SetupArm, UpdateSetup.Choose(Update(Tarball, Deb, TarballArm64, DebArm64, SetupArm), Repo, Architecture.Arm64));
    }

    [Fact]
    public async Task A_release_without_a_package_for_this_app_is_no_update()
    {
        var asked = new List<UpdateInfo>();
        bool HasPackage(UpdateInfo update)
        {
            asked.Add(update);
            return LinuxPackages.In(update, Repo, Architecture.X64).Count > 0;
        }

        var windowsOnly = Update(Setup, SetupArm);
        var both = Update(Setup, Rpm);
        var current = new Version(0, 7, 0);
        var token = TestContext.Current.CancellationToken;

        Assert.Null(await new PackagedUpdateService(new Fixed(windowsOnly), HasPackage).CheckAsync(current, token));
        Assert.Same(both, await new PackagedUpdateService(new Fixed(both), HasPackage).CheckAsync(current, token));
        Assert.Null(await new PackagedUpdateService(new Fixed(null), HasPackage).CheckAsync(current, token));
        Assert.Equal([windowsOnly, both], asked);
    }

    private sealed class Fixed(UpdateInfo? update) : IUpdateService
    {
        public Task<UpdateInfo?> CheckAsync(Version current, CancellationToken cancellationToken = default) => Task.FromResult(update);
    }
}
