using System.Net;
using System.Text;
using AurorisNet.Umbraco.ApplicationVirtualPathFix.BackOffice;
using AurorisNet.Umbraco.ApplicationVirtualPathFix.Diagnostics;
using AurorisNet.Umbraco.ApplicationVirtualPathFix.Hosting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Session;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.HealthChecks;
using Umbraco.Cms.Web.Common.Hosting;
using IHostingEnvironment = Umbraco.Cms.Core.Hosting.IHostingEnvironment;

namespace AurorisNet.Umbraco.ApplicationVirtualPathFix.Tests;

/// <summary>
/// Checks per-installation cookie isolation, canonical virtual-path redirects, and scoped backoffice auth modules.
/// </summary>
public sealed class InstallationCookiesTests(AssetPatchTests.Assets assets) : IClassFixture<AssetPatchTests.Assets>
{
    /// <summary>Checks that Configure appends the installation suffix to Umbraco and ASP.NET Core cookie options.</summary>
    [Fact]
    public void Configure_suffixes_umbraco_and_aspnet_cookie_options()
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Umbraco:CMS:Global:Id"] = id.ToString("D") })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostingEnvironment>(new TestHostingEnvironment("/portal", "My Portal!", @"C:\sites\portal"));
        InstallationCookies.Configure(services);
        using var provider = services.BuildServiceProvider();

        var cookies = provider.GetRequiredService<InstallationCookies>();
        var sibling = new InstallationCookies(configuration, new TestHostingEnvironment("/other", "My Portal!", @"C:\sites\portal"));
        Assert.NotEqual(cookies.Suffix, sibling.Suffix);
        Assert.Equal(CookieSecurePolicy.SameAsRequest, provider.GetRequiredService<IOptions<SessionOptions>>().Value.Cookie.SecurePolicy);
        Assert.Equal(CookieSecurePolicy.SameAsRequest, provider.GetRequiredService<IOptions<CookieTempDataProviderOptions>>().Value.Cookie.SecurePolicy);
        Assert.Equal(CookieSecurePolicy.SameAsRequest, provider.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.Cookie.SecurePolicy);
        Assert.Matches("^-my-portal-[0-9a-f]{12}$", cookies.Suffix);
        Assert.EndsWith(cookies.Suffix, provider.GetRequiredService<IOptions<SecuritySettings>>().Value.AuthCookieName);
#pragma warning disable CS0618
        Assert.EndsWith(cookies.Suffix, provider.GetRequiredService<IOptions<BackOfficeTokenCookieSettings>>().Value.SiteName);
#pragma warning restore CS0618
        Assert.EndsWith(cookies.Suffix, provider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ApplicationScheme).Cookie.Name);
        Assert.Equal(SessionDefaults.CookieName + cookies.Suffix, provider.GetRequiredService<IOptions<SessionOptions>>().Value.Cookie.Name);
        Assert.Equal(CookieTempDataProvider.CookieName + cookies.Suffix, provider.GetRequiredService<IOptions<CookieTempDataProviderOptions>>().Value.Cookie.Name);
        Assert.Equal(AntiforgeryOptions.DefaultCookiePrefix + cookies.Suffix, provider.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.Cookie.Name);
    }

    /// <summary>Checks that Apply redirects mismatched virtual-path casing with 307 while keeping method and query.</summary>
    [Fact]
    public async Task Apply_redirects_mismatched_virtual_path_casing_preserving_method_and_query()
    {
        var cookies = CreateCookies("/portal", "Portal");
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/PORTAL/orders/new";
        context.Request.QueryString = new QueryString("?return=%2Fhome");
        var reached = false;
        await cookies.Apply(context, _ => { reached = true; return Task.CompletedTask; });

        Assert.False(reached);
        Assert.Equal(StatusCodes.Status307TemporaryRedirect, context.Response.StatusCode);
        Assert.Equal("/portal/orders/new?return=%2Fhome", context.Response.Headers.Location.ToString());
    }

    /// <summary>
    /// Checks the suffixes of two known installations exactly. Every cookie name and browser storage key of a site
    /// carries its suffix, so a change in how the suffix is derived signs every user out when the package is updated.
    /// </summary>
    [Fact]
    public void The_suffix_of_a_known_installation_does_not_change()
    {
        const string id = "11111111-2222-3333-4444-555555555555";
        Assert.Equal("-my-portal-e0f49f1ddd19", CreateCookies("/portal", "My Portal!", id: id).Suffix);
        Assert.Equal("-site-666ff6ccaa5b", CreateCookies("/", "", id: id).Suffix);
    }

    /// <summary>
    /// Checks the readable part of the suffix: the site name in lower-case letters and digits with single hyphens
    /// between them, cut to 32 characters with no hyphen at either end, and <c>site</c> for a name that has neither.
    /// </summary>
    [Theory]
    [InlineData("My Portal!", "my-portal")]
    [InlineData("  Tools & Reports (v2)  ", "tools-reports-v2")]
    [InlineData("", "site")]
    [InlineData("!!!", "site")]
    [InlineData("0123456789012345678901234567890123456789", "01234567890123456789012345678901")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa bbbbbbbb", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void The_suffix_names_the_site_in_characters_a_cookie_name_allows(string siteName, string expected)
    {
        Assert.Matches("^-" + expected + "-[0-9a-f]{12}$", CreateCookies("/portal", siteName).Suffix);
    }

    /// <summary>
    /// Checks what tells two installations apart. With <c>Umbraco:CMS:Global:Id</c> it is that ID, however the GUID is
    /// written and wherever the site's folder is; without it, the site's folder. Either way the virtual path counts too,
    /// with or without a trailing slash, so sites that share an ID or a folder still get their own cookies.
    /// </summary>
    [Fact]
    public void The_suffix_identifies_the_installation_by_its_id_or_folder_and_its_virtual_path()
    {
        const string id = "11111111-2222-3333-4444-aaaaaaaaaaaa";
        var configured = CreateCookies("/portal", "Portal", id: id).Suffix;
        Assert.Equal(configured, CreateCookies("/portal", "Portal", id: "{" + id.ToUpperInvariant() + "}").Suffix);
        Assert.Equal(configured, CreateCookies("/portal", "Portal", id: " " + id.Replace("-", "") + " ").Suffix);
        Assert.Equal(configured, CreateCookies("/portal/", "Portal", id: id).Suffix);
        Assert.Equal(configured, CreateCookies("/portal", "Portal", id: id, physicalPath: @"D:\moved").Suffix);
        Assert.NotEqual(configured, CreateCookies("/portal", "Portal", id: "11111111-2222-3333-4444-bbbbbbbbbbbb").Suffix);
        Assert.NotEqual(configured, CreateCookies("/other", "Portal", id: id).Suffix);
        Assert.NotEqual(configured, CreateCookies("/", "Portal", id: id).Suffix);

        var unconfigured = CreateCookies("/portal", "Portal", physicalPath: @"C:\sites\one").Suffix;
        Assert.NotEqual(configured, unconfigured);
        Assert.Equal(unconfigured, CreateCookies("/portal", "Portal", physicalPath: @"C:\sites\one").Suffix);
        Assert.NotEqual(unconfigured, CreateCookies("/portal", "Portal", physicalPath: @"C:\sites\two").Suffix);
        Assert.NotEqual(unconfigured, CreateCookies("/other", "Portal", physicalPath: @"C:\sites\one").Suffix);
    }

    /// <summary>
    /// Checks which requests Apply redirects: those whose first segments are the virtual path in another casing, whether
    /// the prefix is still in the path or the host has moved it into the path base. The configured spelling, a path that
    /// only starts with the prefix's text, a request outside the virtual path and every request to a site at the root
    /// go on to the rest of the pipeline.
    /// </summary>
    [Theory]
    [InlineData("/portal", "", "/Portal", "/portal")]
    [InlineData("/portal", "", "/PORTAL/", "/portal/")]
    [InlineData("/portal", "/PORTAL", "/orders/new", "/portal/orders/new")]
    [InlineData("/a/b", "", "/A/b/page", "/a/b/page")]
    [InlineData("/portal", "", "/portal/Orders", null)]
    [InlineData("/portal", "/portal", "/Orders", null)]
    [InlineData("/portal", "", "/PORTALX", null)]
    [InlineData("/portal", "", "/PORTAL-other/x", null)]
    [InlineData("/portal", "", "/", null)]
    [InlineData("/", "", "/PORTAL/x", null)]
    public async Task Apply_redirects_only_another_casing_of_the_virtual_path(string virtualPath, string pathBase, string path, string? location)
    {
        var cookies = CreateCookies(virtualPath, "Portal");
        var context = new DefaultHttpContext();
        context.Request.PathBase = pathBase;
        context.Request.Path = path;
        var reached = false;
        await cookies.Apply(context, _ => { reached = true; return Task.CompletedTask; });

        Assert.Equal(location is null, reached);
        Assert.Equal(location is null ? StatusCodes.Status200OK : StatusCodes.Status307TemporaryRedirect, context.Response.StatusCode);
        Assert.Equal(location ?? "", context.Response.Headers.Location.ToString());
    }

    /// <summary>
    /// Checks which outgoing cookies Apply moves from the root to the virtual path: those with the installation's suffix
    /// in their name, also in front of an ending such as <c>_EXPOSED</c>. A cookie that names its own path keeps it, and
    /// a cookie without the suffix is not the installation's to move. A request that reached the site outside the path
    /// base gets the configured virtual path, so the cookie still stays with this installation.
    /// </summary>
    [Theory]
    [InlineData("/portal")]
    [InlineData("")]
    public async Task Apply_scopes_only_the_installations_cookies_that_have_the_default_path(string pathBase)
    {
        var cookies = CreateCookies("/portal", "Portal");
        var context = new DefaultHttpContext();
        context.Request.PathBase = pathBase;
        context.Request.Path = "/page";
        await cookies.Apply(context, ctx =>
        {
            ctx.Response.Cookies.Append("UMB_UCONTEXT" + cookies.Suffix + "_EXPOSED", "1");
            ctx.Response.Cookies.Append(Constants.Web.PreviewCookieName, "active", new CookieOptions { Path = "/portal/umbraco" });
            ctx.Response.Cookies.Append("theme", "dark");
            return Task.CompletedTask;
        });

        var paths = SetCookies(context).ToDictionary(cookie => cookie.Name.ToString(), cookie => cookie.Path.ToString());
        Assert.Equal(3, paths.Count);
        Assert.Equal("/portal", paths["UMB_UCONTEXT" + cookies.Suffix + "_EXPOSED"]);
        Assert.Equal("/portal/umbraco", paths[Constants.Web.PreviewCookieName + cookies.Suffix]);
        Assert.Equal("/", paths["theme"]);
    }

    /// <summary>
    /// Checks that a site at the root, which has no virtual path to scope cookies to, still gives its fixed-name cookies
    /// the installation's suffix and leaves them at the root.
    /// </summary>
    [Fact]
    public async Task A_site_at_the_root_renames_cookies_and_leaves_their_path()
    {
        var cookies = CreateCookies("/", "Root");
        var context = new DefaultHttpContext();
        context.Request.Path = "/page";
        await cookies.Apply(context, ctx =>
        {
            ctx.Response.Cookies.Append(Constants.Web.PreviewCookieName, "active");
            return Task.CompletedTask;
        });

        var preview = Assert.Single(SetCookies(context));
        Assert.Equal(Constants.Web.PreviewCookieName + cookies.Suffix, preview.Name.ToString());
        Assert.Equal("/", preview.Path.ToString());
    }

    /// <summary>Checks that Apply isolates built-in and host-added fixed cookies and scopes paths to the mount.</summary>
    [Fact]
    public async Task Apply_isolates_fixed_and_additional_cookies_and_scopes_cookie_path()
    {
        var cookies = CreateCookies("/portal", "Portal", "Custom.HostCookie");
        var context = new DefaultHttpContext();
        context.Request.PathBase = "/portal";
        context.Request.Path = "/page";
        context.Request.Headers.Cookie = $"{Constants.Web.PreviewCookieName}=shared-sibling; Custom.HostCookie{cookies.Suffix}=mine";

        string? previewSeen = null;
        string? customSeen = null;
        await cookies.Apply(context, ctx =>
        {
            previewSeen = ctx.Request.Cookies[Constants.Web.PreviewCookieName];
            customSeen = ctx.Request.Cookies["Custom.HostCookie"];
            ctx.Response.Cookies.Append(Constants.Web.PreviewCookieName, "active", new CookieOptions { HttpOnly = true });
            ctx.Response.Cookies.Append("__Host-umbRefreshToken" + cookies.Suffix, "refresh", new CookieOptions { Secure = true, HttpOnly = true });
            ctx.Response.Cookies.Delete("Custom.HostCookie", new CookieOptions { HttpOnly = true });
            return Task.CompletedTask;
        });

        Assert.Null(previewSeen);
        Assert.Equal("mine", customSeen);

        var setCookies = context.Response.Headers.SetCookie.Select(v => SetCookieHeaderValue.Parse(v!)).ToArray();
        var preview = Assert.Single(setCookies, c => c.Name.Value == Constants.Web.PreviewCookieName + cookies.Suffix);
        Assert.Equal("/portal", preview.Path.Value);
        var hostCookie = Assert.Single(setCookies, c => c.Name.Value == "__Host-umbRefreshToken" + cookies.Suffix);
        Assert.Equal("/", hostCookie.Path.Value);
        var deleted = Assert.Single(setCookies, c => c.Name.Value == "Custom.HostCookie" + cookies.Suffix);
        Assert.Equal("/portal", deleted.Path.Value);
        Assert.True(deleted.Expires <= DateTimeOffset.UtcNow);
    }

    /// <summary>Checks that BackOfficeAuthFiles scopes auth keys per installation and varies its content hash.</summary>
    [Fact]
    public void BackOfficeAuthFiles_scopes_auth_keys_and_varies_content_hash_by_installation()
    {
        var firstCookies = CreateCookies("/site-a", "Site A", id: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var secondCookies = CreateCookies("/site-b", "Site B", id: "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        using var warnings = new RecordedWarnings();
        var status = new VirtualPathStatus();

        var first = new BackOfficeAuthFiles(assets.Files, firstCookies, warnings, status);
        var second = new BackOfficeAuthFiles(assets.Files, secondCookies, warnings, status);

        // Each key and the popup call the package scopes is still in the release under test's modules.
        Assert.Empty(warnings.Messages);
        Assert.Empty(status.Problems);
        Assert.NotEqual(first.ContentHash, second.ContentHash);
        var auth = first.GetFileInfo("/umbraco/backoffice/packages/core/auth/index.js");
        Assert.True(auth.Exists);
        using var authReader = new StreamReader(auth.CreateReadStream(), Encoding.UTF8);
        var authContent = authReader.ReadToEnd();
        Assert.Contains($"\"umb:auth{firstCookies.Suffix}\"", authContent);
        Assert.Contains($"\"umb:token-refresh{firstCookies.Suffix}\"", authContent);
        Assert.Contains($"\"umb:pkce{firstCookies.Suffix}\"", authContent);
        Assert.Contains("openInstallationAuthPopup(", authContent);
        // Every popup Umbraco opens goes through the function the package adds, which alone calls window.open.
        Assert.Equal(authContent.IndexOf("window.open(", StringComparison.Ordinal), authContent.LastIndexOf("window.open(", StringComparison.Ordinal));
        Assert.Contains("return window.open(url, name, features);", authContent);
        // The browser loads the scoped module in place of Umbraco's, so it must still be a JavaScript module.
        new Acornima.Parser().ParseModule(authContent, "auth/index.js with scoped keys");

        var utils = first.GetFileInfo("/umbraco/backoffice/packages/core/utils/index.js");
        Assert.True(utils.Exists);
        using var utilsReader = new StreamReader(utils.CreateReadStream(), Encoding.UTF8);
        var utilsContent = utilsReader.ReadToEnd();
        Assert.Contains($"\"umb:auth:redirect{firstCookies.Suffix}\"", utilsContent);
        new Acornima.Parser().ParseModule(utilsContent, "utils/index.js with scoped keys");
    }

    /// <summary>
    /// Checks that the log and the health check name each key or call that Umbraco's auth module no longer contains, as
    /// a later Umbraco release may rename one, because sites that share a hostname then share that part of their
    /// sign-in state again. What the module still contains is scoped as before.
    /// </summary>
    [Fact]
    public async Task BackOfficeAuthFiles_reports_what_a_changed_auth_module_no_longer_contains()
    {
        const string authPath = "/umbraco/backoffice/packages/core/auth/index.js";
        var cookies = CreateCookies("/portal", "Portal");
        // This module has renamed the PKCE key and opens no popup.
        var files = new ModuleFiles(new Dictionary<string, string>
        {
            [authPath] = "const keys = [\"umb:auth\", \"umb:token-refresh\", \"umb:pkce-state\"];",
            ["/umbraco/backoffice/packages/core/utils/index.js"] = "const key = \"umb:auth:redirect\";",
        });
        using var warnings = new RecordedWarnings();
        var status = new VirtualPathStatus();

        var scoped = new BackOfficeAuthFiles(files, cookies, warnings, status);

        Assert.Equal(2, warnings.Messages.Count);
        Assert.Contains(warnings.Messages, message => message.Contains("\"umb:pkce\" in Umbraco auth module", StringComparison.Ordinal));
        Assert.Contains(warnings.Messages, message => message.Contains("window.open( in Umbraco auth module", StringComparison.Ordinal));
        using var reader = new StreamReader(scoped.GetFileInfo(authPath).CreateReadStream(), Encoding.UTF8);
        Assert.StartsWith($"const keys = [\"umb:auth{cookies.Suffix}\", \"umb:token-refresh{cookies.Suffix}\", \"umb:pkce-state\"];",
            reader.ReadToEnd(), StringComparison.Ordinal);

        Assert.Equal(
        [
            $"Umbraco's {authPath} no longer contains \"umb:pkce\", so backoffice sessions are not fully separated from other sites on this hostname.",
            $"Umbraco's {authPath} no longer contains window.open(, so backoffice sessions are not fully separated from other sites on this hostname.",
        ], status.Problems);
        // The health check shows each as an error, under a virtual path and at the root, where the sessions are kept
        // apart too, and no longer says that every file was patched.
        status.AssetsPrepared(20);
        foreach (var virtualPath in new[] { "/portal", "/" })
        {
            var results = await HealthAsync(virtualPath, status);
            Assert.Equal(2, results.Count(result => result.ResultType == StatusResultType.Error));
            Assert.Contains(results, result => result.ResultType == StatusResultType.Error
                && WebUtility.HtmlDecode(result.Message).Contains("no longer contains \"umb:pkce\"", StringComparison.Ordinal));
            Assert.DoesNotContain(results, result => result.Message.Contains("were patched", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// Checks that a missing auth or utils module is a warning in the log and an error in the health check that names
    /// the file. A site whose web root lacks one serves Umbraco's own module, or none, so its backoffice sessions are
    /// not kept apart from other sites on the hostname, and nothing said so.
    /// </summary>
    [Theory]
    [InlineData("auth")]
    [InlineData("utils")]
    public async Task BackOfficeAuthFiles_reports_a_missing_module(string missing)
    {
        var modules = new Dictionary<string, string>
        {
            ["/umbraco/backoffice/packages/core/auth/index.js"] =
                "const keys = [\"umb:auth\", \"umb:token-refresh\", \"umb:pkce\"]; window.open(url, name);",
            ["/umbraco/backoffice/packages/core/utils/index.js"] = "const key = \"umb:auth:redirect\";",
        };
        var path = $"/umbraco/backoffice/packages/core/{missing}/index.js";
        modules.Remove(path);
        using var warnings = new RecordedWarnings();
        var status = new VirtualPathStatus();

        var scoped = new BackOfficeAuthFiles(new ModuleFiles(modules), CreateCookies("/portal", "Portal"), warnings, status);

        Assert.False(scoped.GetFileInfo(path).Exists);
        Assert.Contains($"did not find Umbraco {missing} module at {path}", Assert.Single(warnings.Messages), StringComparison.Ordinal);
        Assert.Equal([$"Umbraco's {path} was not found, so backoffice sessions are not fully separated from other sites on this hostname."],
            status.Problems);
        // The module that is there is still scoped.
        Assert.True(scoped.GetFileInfo(modules.Keys.Single()).Exists);
        var error = Assert.Single(await HealthAsync("/portal", status), result => result.ResultType == StatusResultType.Error);
        Assert.Contains(path, error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Checks that the auth files the site registers report to the status the site registers, which the health check
    /// reads: resolved from the services as the composer registers them, a web root without Umbraco's modules leaves a
    /// problem for each in that status and a warning for each in the site's log.
    /// </summary>
    [Fact]
    public void The_registered_auth_files_report_to_the_registered_status_and_log()
    {
        using var warnings = new RecordedWarnings();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(warnings));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IHostingEnvironment>(new TestHostingEnvironment("/portal", "Portal", "/sites/portal"));
        services.AddSingleton<IWebHostEnvironment>(new WebRoot(new ModuleFiles([])));
        InstallationCookies.Configure(services);
        services.AddSingleton<BackOfficeAuthFiles>();
        services.AddSingleton<VirtualPathStatus>();
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<BackOfficeAuthFiles>();

        Assert.Equal(2, provider.GetRequiredService<VirtualPathStatus>().Problems.Count);
        Assert.Equal(2, warnings.Messages.Count);
    }

    /// <summary>
    /// Checks the real backoffice path generator, which the other tests replace with a fixed one. It keeps Umbraco's
    /// paths under the virtual path, and its cache-busting hash differs from Umbraco's own and follows the scoped auth
    /// modules: the same for the same installation on every start and server, and another for another installation, so
    /// a browser never runs a cached module that carries another installation's keys.
    /// </summary>
    [Fact]
    public void The_cache_bust_hash_follows_the_scoped_auth_modules_and_keeps_Umbracos_paths()
    {
        var hosting = new TestHostingEnvironment("/portal");
        var version = new TestUmbracoVersion(UmbracoUnderTest.Release);
        BackOfficePaths Paths(string id) => new(hosting, version, new BackOfficeAuthFiles(assets.Files, CreateCookies("/portal", "Portal", id: id)));

        var paths = Paths("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

        Assert.Equal("/portal/umbraco", paths.BackOfficePath);
        Assert.Equal("/portal/umbraco/backoffice", paths.BackOfficeVirtualDirectory);
        Assert.Matches("^[0-9a-f]{64}$", paths.BackOfficeCacheBustHash);
        Assert.Equal("/portal/umbraco/backoffice/" + paths.BackOfficeCacheBustHash, paths.BackOfficeAssetsPath);
        Assert.Equal(paths.BackOfficeCacheBustHash, Paths("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa").BackOfficeCacheBustHash);
        Assert.NotEqual(paths.BackOfficeCacheBustHash, Paths("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb").BackOfficeCacheBustHash);
        Assert.NotEqual(new UmbracoBackOfficePathGenerator(hosting, version).BackOfficeCacheBustHash, paths.BackOfficeCacheBustHash);
    }

    /// <summary>
    /// Runs the health check for a site under <paramref name="virtualPath"/> with the recorded
    /// <paramref name="status"/>, during a request that arrives with that path base.
    /// </summary>
    private static async Task<HealthCheckStatus[]> HealthAsync(string virtualPath, VirtualPathStatus status)
    {
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext { Request = { PathBase = virtualPath.TrimEnd('/') } } };
        var check = new VirtualPathHealthCheck(status, new TestHostingEnvironment(virtualPath), new TestUmbracoVersion(UmbracoUnderTest.Release), http);
        return (await check.GetStatusAsync()).ToArray();
    }

    /// <summary>Reads the cookies the response sets.</summary>
    private static SetCookieHeaderValue[] SetCookies(HttpContext context)
        => context.Response.Headers.SetCookie.Select(value => SetCookieHeaderValue.Parse(value!)).ToArray();

    /// <summary>
    /// Creates the cookies of a site named <paramref name="siteName"/> under <paramref name="virtualPath"/>, with
    /// <paramref name="id"/> as its <c>Umbraco:CMS:Global:Id</c> when given, and in the folder
    /// <paramref name="physicalPath"/> or one named after the site.
    /// </summary>
    private static InstallationCookies CreateCookies(string virtualPath, string siteName, string? extraCookie = null, string? id = null,
        string? physicalPath = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(id is null ? [] : new Dictionary<string, string?> { ["Umbraco:CMS:Global:Id"] = id })
            .Build();
        var options = new InstallationCookiesOptions();
        if (extraCookie is not null) options.AdditionalCookieNames.Add(extraCookie);
        return new InstallationCookies(config, new TestHostingEnvironment(virtualPath, siteName, physicalPath ?? @"C:\sites\" + siteName),
            Options.Create(options));
    }

    /// <summary>Serves <paramref name="modules"/>, each script's text by its web root path, and no other file.</summary>
    private sealed class ModuleFiles(Dictionary<string, string> modules) : IFileProvider
    {
        /// <summary>Returns the script at <paramref name="subpath"/>, or a missing file.</summary>
        public IFileInfo GetFileInfo(string subpath)
            => modules.TryGetValue(subpath, out var script) ? new Module(subpath, Encoding.UTF8.GetBytes(script)) : new NotFoundFileInfo(subpath);
        /// <summary>Lists nothing, because the modules are read by path.</summary>
        public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;
        /// <summary>Returns a token that never changes.</summary>
        public IChangeToken Watch(string filter) => NullChangeToken.Singleton;
    }

    /// <summary>
    /// A web host environment whose web root is <paramref name="files"/>. Members the auth files don't read throw
    /// <see cref="NotSupportedException"/>.
    /// </summary>
    private sealed class WebRoot(IFileProvider files) : IWebHostEnvironment
    {
        public IFileProvider WebRootFileProvider { get; set; } = files;
        public string WebRootPath { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public string ApplicationName { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public IFileProvider ContentRootFileProvider { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public string ContentRootPath { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public string EnvironmentName { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    }

    /// <summary>A script held in memory, at <paramref name="path"/> in the web root.</summary>
    private sealed class Module(string path, byte[] bytes) : IFileInfo
    {
        public bool Exists => true;
        public bool IsDirectory => false;
        public string Name => Path.GetFileName(path);
        public long Length => bytes.LongLength;
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public string? PhysicalPath => null;
        /// <summary>Opens a read-only stream over the script.</summary>
        public Stream CreateReadStream() => new MemoryStream(bytes, writable: false);
    }
}
