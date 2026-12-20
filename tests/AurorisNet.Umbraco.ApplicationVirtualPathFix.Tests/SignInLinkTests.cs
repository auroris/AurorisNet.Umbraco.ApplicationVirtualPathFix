using System.Reflection;
using AurorisNet.Umbraco.ApplicationVirtualPathFix.BackOffice;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services.OperationStatus;

namespace AurorisNet.Umbraco.ApplicationVirtualPathFix.Tests;

/// <summary>
/// Checks the invitation and password-reset links that Umbraco emails to users, without starting a site. A wrong link
/// keeps an invited user out, and only the <c>full</c> browser case follows such an email.
/// </summary>
public sealed class SignInLinkTests
{
    private const string Query = "?flow=reset-password&userId=1&resetCode=a%2Bb%2F%3D";

    /// <summary>
    /// Checks that a link without the virtual path gets it once, in front of Umbraco's path, and keeps its scheme, host,
    /// port and query exactly. A path that only starts with the prefix's text, such as <c>/portal-other</c>, counts as
    /// unprefixed, and a prefix with a space and a <c>#</c> arrives percent-encoded.
    /// </summary>
    [Theory]
    [InlineData("/portal", "https://site.test/umbraco/login", "https://site.test/portal/umbraco/login")]
    [InlineData("/portal/", "https://site.test/umbraco/login", "https://site.test/portal/umbraco/login")]
    [InlineData("/a/b", "https://site.test/umbraco/login", "https://site.test/a/b/umbraco/login")]
    [InlineData("/portal", "http://site.test:8080/umbraco/login", "http://site.test:8080/portal/umbraco/login")]
    [InlineData("/portal", "https://site.test/portal-other/umbraco/login", "https://site.test/portal/portal-other/umbraco/login")]
    [InlineData("/teams/Project #1", "https://site.test/umbraco/login", "https://site.test/teams/Project%20%231/umbraco/login")]
    public void Links_get_the_virtual_path_once_and_keep_their_query(string prefix, string link, string expected)
    {
        var result = SignInLinks.WithVirtualPath(Created(new Uri(link + Query)), new TestHostingEnvironment(prefix));

        Assert.True(result.Success);
        Assert.Equal(UserOperationStatus.Success, result.Status);
        // The reset code is signed, so the query must arrive byte for byte.
        Assert.Equal(expected + Query, result.Result!.AbsoluteUri);
    }

    /// <summary>
    /// Checks that a link that already has the virtual path, in any casing, and every link of a site at the root come
    /// back as the same <see cref="Uri"/>, so a release of Umbraco that adds the prefix itself is not prefixed twice.
    /// A prefix with a space, a <c>#</c> or a letter outside ASCII is percent-encoded in such a link.
    /// </summary>
    [Theory]
    [InlineData("/portal", "https://site.test/portal/umbraco/login")]
    [InlineData("/portal", "https://site.test/PORTAL/umbraco/login")]
    [InlineData("/a/b", "https://site.test/a/b/umbraco/login")]
    [InlineData("/teams/Project #1", "https://site.test/teams/Project%20%231/umbraco/login")]
    [InlineData("/teams/Project #1", "https://site.test/Teams/project%20%231/umbraco/login")]
    [InlineData("/caf\u00e9 #1", "https://site.test/caf%c3%a9%20%231/umbraco/login")]
    [InlineData("/", "https://site.test/umbraco/login")]
    public void Links_that_need_no_prefix_come_back_unchanged(string prefix, string link)
    {
        var created = new Uri(link + Query);

        var result = SignInLinks.WithVirtualPath(Created(created), new TestHostingEnvironment(prefix));

        Assert.True(result.Success);
        Assert.Same(created, result.Result);
    }

    /// <summary>
    /// Checks that a failed attempt keeps its status and its result, so the caller sees Umbraco's reason and no link is
    /// made up for a user who has none.
    /// </summary>
    [Fact]
    public void A_failed_attempt_is_returned_as_it_is()
    {
        var placeholder = new Uri("https://site.test/umbraco/login");

        var result = SignInLinks.WithVirtualPath(Failed(UserOperationStatus.UserNotFound, placeholder), new TestHostingEnvironment("/portal"));

        Assert.False(result.Success);
        Assert.Equal(UserOperationStatus.UserNotFound, result.Status);
        Assert.Same(placeholder, result.Result);
    }

    /// <summary>
    /// Checks that the wrapped providers hand the user to Umbraco's provider and add the virtual path to the link it
    /// creates, for invitations and password resets alike. The wrappers name the methods they replace, so this also
    /// fails when a name no longer matches the interface and the call passes through unchanged.
    /// </summary>
    [Fact]
    public async Task The_wrapped_providers_add_the_virtual_path_to_the_link_Umbraco_creates()
    {
        var hosting = new TestHostingEnvironment("/portal");
        var umbraco = new UmbracoLinks(new Uri("https://site.test/umbraco/login" + Query));
        var user = DispatchProxy.Create<IUser, UnusedUser>();

        var invitation = await SignInLinks.Invitations(umbraco, hosting).CreateInviteUriAsync(user);
        var reset = await SignInLinks.PasswordResets(umbraco, hosting).CreateForgotPasswordUriAsync(user);

        Assert.Equal("https://site.test/portal/umbraco/login" + Query, invitation.Result!.AbsoluteUri);
        Assert.Equal("https://site.test/portal/umbraco/login" + Query, reset.Result!.AbsoluteUri);
        Assert.Equal(2, umbraco.Users.Count);
        Assert.All(umbraco.Users, asked => Assert.Same(user, asked));
    }

    /// <summary>Returns a successful attempt that created <paramref name="link"/>, as Umbraco's providers do.</summary>
    private static Attempt<Uri, UserOperationStatus> Created(Uri link)
        => Attempt.SucceedWithStatus(UserOperationStatus.Success, link);

    /// <summary>
    /// Returns a failed attempt with <paramref name="status"/> and <paramref name="link"/> as its result.
    /// </summary>
    private static Attempt<Uri, UserOperationStatus> Failed(UserOperationStatus status, Uri link)
        => Attempt.FailWithStatus(status, link);

    /// <summary>
    /// Stands for Umbraco's invitation and password-reset link providers: creates <paramref name="link"/> for every user
    /// and records the users it was asked about.
    /// </summary>
    private sealed class UmbracoLinks(Uri link) : IInviteUriProvider, IForgotPasswordUriProvider
    {
        /// <summary>The users the providers were asked to create a link for, in order.</summary>
        public List<IUser> Users { get; } = [];

        /// <summary>Records <paramref name="invitee"/> and returns the link.</summary>
        public Task<Attempt<Uri, UserOperationStatus>> CreateInviteUriAsync(IUser invitee)
        {
            Users.Add(invitee);
            return Task.FromResult(Created(link));
        }

        /// <summary>Records <paramref name="user"/> and returns the link.</summary>
        public Task<Attempt<Uri, UserOperationStatus>> CreateForgotPasswordUriAsync(IUser user)
        {
            Users.Add(user);
            return Task.FromResult(Created(link));
        }
    }

    /// <summary>A user whose members nothing may read: the wrappers pass it on without looking at it.</summary>
    internal class UnusedUser : DispatchProxy
    {
        /// <summary>Throws <see cref="NotSupportedException"/> for every member.</summary>
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new NotSupportedException($"The sign-in link wrappers must not read {targetMethod?.Name}.");
    }
}
