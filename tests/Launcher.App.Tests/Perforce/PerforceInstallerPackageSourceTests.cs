using System.Net;
using System.Net.Http;
using Launcher.App.Perforce;

namespace Launcher.App.Tests.Perforce;

public sealed class PerforceInstallerPackageSourceTests
{
    [Fact]
    public async Task GetLatestAsync_selects_the_latest_x64_burn_installer_and_manifest_hash()
    {
        const string listing = """
            [
              { "name": "242.62.3", "type": "dir" },
              { "name": "242.63.3", "type": "dir" },
              { "name": "readme.md", "type": "file" }
            ]
            """;
        const string manifest = """
            PackageIdentifier: Perforce.P4V
            PackageVersion: 242.63.3
            Installers:
            - Architecture: x64
              InstallerType: wix
              InstallerUrl: https://filehost.perforce.com/perforce/r26.3/bin.ntx64/p4vinst64.msi
              InstallerSha256: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            - Architecture: x64
              InstallerType: burn
              InstallerUrl: https://filehost.perforce.com/perforce/r26.3/bin.ntx64/p4vinst64.exe
              InstallerSha256: 7EC701333A20BD91F1F94C8C22A46E6960126620099655A3C285C0B67588312B
            """;
        var handler = new QueueHttpMessageHandler(listing, manifest);
        using var httpClient = new HttpClient(handler);
        var source = new PerforceInstallerPackageSource(
            httpClient,
            new Uri("https://api.example/"),
            new Uri("https://raw.example/"));

        var package = await source.GetLatestAsync();

        Assert.Equal(
            "https://filehost.perforce.com/perforce/r26.3/bin.ntx64/p4vinst64.exe",
            package.DownloadUri.AbsoluteUri);
        Assert.Equal("7EC701333A20BD91F1F94C8C22A46E6960126620099655A3C285C0B67588312B", package.Sha256);
        Assert.Equal(
            "https://api.example/repos/microsoft/winget-pkgs/contents/manifests/p/Perforce/P4V",
            handler.RequestedUris[0].AbsoluteUri);
        Assert.Equal(
            "https://raw.example/microsoft/winget-pkgs/master/manifests/p/Perforce/P4V/242.63.3/Perforce.P4V.installer.yaml",
            handler.RequestedUris[1].AbsoluteUri);
    }

    [Fact]
    public async Task GetLatestAsync_rejects_installer_urls_outside_the_official_perforce_host()
    {
        const string listing = "[{\"name\":\"242.63.3\",\"type\":\"dir\"}]";
        const string manifest = """
            PackageVersion: 242.63.3
            Installers:
            - Architecture: x64
              InstallerType: burn
              InstallerUrl: https://example.invalid/p4vinst64.exe
              InstallerSha256: 7EC701333A20BD91F1F94C8C22A46E6960126620099655A3C285C0B67588312B
            """;
        using var httpClient = new HttpClient(new QueueHttpMessageHandler(listing, manifest));
        var source = new PerforceInstallerPackageSource(
            httpClient,
            new Uri("https://api.example/"),
            new Uri("https://raw.example/"));

        await Assert.ThrowsAsync<InvalidDataException>(() => source.GetLatestAsync());
    }

    private sealed class QueueHttpMessageHandler(params string[] responses) : HttpMessageHandler
    {
        private int _responseIndex;

        public List<Uri> RequestedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestedUris.Add(request.RequestUri ?? throw new InvalidOperationException("Request URI is missing."));
            var response = responses[_responseIndex++];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response)
            });
        }
    }
}
