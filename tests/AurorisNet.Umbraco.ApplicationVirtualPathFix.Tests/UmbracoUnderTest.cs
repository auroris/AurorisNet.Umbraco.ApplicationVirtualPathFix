using System.Reflection;
using AurorisNet.Umbraco.ApplicationVirtualPathFix.Assets;
using AurorisNet.Umbraco.ApplicationVirtualPathFix.UmbracoVersions;
using Umbraco.Cms.Core.Configuration;

namespace AurorisNet.Umbraco.ApplicationVirtualPathFix.Tests;

/// <summary>
/// The Umbraco release the tests run against, which the build chooses with <c>-p:UmbracoVersion</c>, and the releases the
/// package supports.
/// </summary>
internal static class UmbracoUnderTest
{
    /// <summary>The release of the loaded Umbraco assemblies, such as 18.2.1.</summary>
    internal static readonly Version Release = AssetPatcher.Release(new UmbracoVersion().SemanticVersion);

    /// <summary>
    /// The releases listed in <c>UmbracoReleases</c> in <c>Directory.Build.props</c>, in the order listed, which should
    /// be oldest first.
    /// </summary>
    internal static readonly Version[] SupportedReleases = typeof(UmbracoUnderTest).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(attribute => attribute.Key == "UmbracoReleases").Value!
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Version.Parse).ToArray();

    /// <summary>The entries of the patch list that apply to <see cref="Release"/>, in list order.</summary>
    internal static AssetPatch[] Patches => AssetPatcher.For(Release);

    /// <summary>What the package does differently for <see cref="Release"/>'s major version.</summary>
    internal static UmbracoMajor Major => UmbracoMajor.For(Release);

    /// <summary>
    /// Whether the preview window of <see cref="Release"/> can connect to the preview hub, which tells it to refresh
    /// when a draft is saved. Umbraco before 17.7.1 and 18.2.1 leaves the hub open to anonymous clients, and the
    /// window's negotiate request and its transport request reach the hub as different users. ASP.NET Core 10.0.15 and
    /// later binds a SignalR connection to the user that negotiated it and answers such a transport request with 403
    /// and "The user associated with this connection changed", so on those releases the window shows the draft it
    /// opened with and stays as it is. Umbraco 17.7.1 and 18.2.1 authorize the hub, which gives both requests the same
    /// user. The package handles the two requests alike, so the refusal is Umbraco's own.
    /// </summary>
    internal static bool PreviewHubConnects => Release >= (Release.Major < 18 ? new Version(17, 7, 1) : new Version(18, 2, 1));
}
