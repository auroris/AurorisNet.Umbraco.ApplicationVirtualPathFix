using AurorisNet.Umbraco.ApplicationVirtualPathFix.Composition;

namespace AurorisNet.Umbraco.ApplicationVirtualPathFix.Tests;

/// <summary>
/// Checks that the package's decorators replace the right registration, keep its lifetime, and forward every member of
/// the Umbraco interfaces they implement.
/// </summary>
public sealed class DecoratorTests
{
    /// <summary>A non-disposable decorator still leaves disposal of the original scoped service to the container.</summary>
    [Fact]
    public async Task The_scope_disposes_a_decorated_async_disposable()
    {
        var services = new ServiceCollection();
        services.AddScoped<IProvider>(_ => new AsyncProvider());
        ApplicationVirtualPathFixComposer.Decorate<IProvider>(services, true, (_, native) => new WrappedProvider(native));
        await using var root = services.BuildServiceProvider(validateScopes: true);
        AsyncProvider native;
        await using (var scope = root.CreateAsyncScope())
        {
            var wrapper = Assert.IsType<WrappedProvider>(scope.ServiceProvider.GetRequiredService<IProvider>());
            native = Assert.IsType<AsyncProvider>(wrapper.Native);
            Assert.False(native.Disposed);
        }
        Assert.True(native.Disposed);
    }

    /// <summary>
    /// Checks that a service registered by type, as Umbraco registers the services the package decorates, is wrapped and
    /// keeps its lifetime: one instance for a singleton, one in each scope for a scoped service, and a new one on every
    /// request for a transient service.
    /// </summary>
    [Theory]
    [InlineData(ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public void A_service_registered_by_type_is_wrapped_and_keeps_its_lifetime(ServiceLifetime lifetime)
    {
        IServiceCollection services = new ServiceCollection();
        services.Add(ServiceDescriptor.Describe(typeof(IProvider), typeof(PlainProvider), lifetime));
        ApplicationVirtualPathFixComposer.Decorate<IProvider>(services, true, (_, native) => new WrappedProvider(native));
        using var root = services.BuildServiceProvider(validateScopes: true);
        using var scope = root.CreateScope();
        using var otherScope = root.CreateScope();

        var first = Assert.IsType<WrappedProvider>(scope.ServiceProvider.GetRequiredService<IProvider>());
        var second = Assert.IsType<WrappedProvider>(scope.ServiceProvider.GetRequiredService<IProvider>());
        var elsewhere = Assert.IsType<WrappedProvider>(otherScope.ServiceProvider.GetRequiredService<IProvider>());

        Assert.IsType<PlainProvider>(first.Native);
        Assert.Equal(lifetime != ServiceLifetime.Transient, ReferenceEquals(first, second));
        Assert.Equal(lifetime != ServiceLifetime.Transient, ReferenceEquals(first.Native, second.Native));
        Assert.Equal(lifetime == ServiceLifetime.Singleton, ReferenceEquals(first, elsewhere));
        Assert.Equal(lifetime == ServiceLifetime.Singleton, ReferenceEquals(first.Native, elsewhere.Native));
    }

    /// <summary>
    /// Checks that only the last unkeyed registration is wrapped, where it stands, because that is the one a site
    /// resolves. An earlier registration and a keyed one stay as they are, and a service registered as an instance is
    /// wrapped around that instance.
    /// </summary>
    [Fact]
    public void Only_the_last_unkeyed_registration_is_wrapped()
    {
        var first = new PlainProvider();
        var last = new PlainProvider();
        var keyed = new PlainProvider();
        var services = new ServiceCollection();
        services.AddSingleton<IProvider>(first);
        services.AddSingleton<IProvider>(last);
        services.AddKeyedSingleton<IProvider>("keyed", keyed);
        ApplicationVirtualPathFixComposer.Decorate<IProvider>(services, true, (_, native) => new WrappedProvider(native));
        using var root = services.BuildServiceProvider(validateScopes: true);

        var all = root.GetServices<IProvider>().ToArray();

        Assert.Equal(2, all.Length);
        Assert.Same(first, all[0]);
        Assert.Same(last, Assert.IsType<WrappedProvider>(all[1]).Native);
        Assert.Same(all[1], root.GetRequiredService<IProvider>());
        Assert.Same(keyed, root.GetRequiredKeyedService<IProvider>("keyed"));
    }

    /// <summary>
    /// Checks that decorating a service nobody registered changes nothing when the service is optional, as the sign-in
    /// link providers are on a site without the management API, and otherwise fails with an error that names the
    /// service. A keyed registration does not count as the service.
    /// </summary>
    [Fact]
    public void A_missing_service_is_an_error_only_when_the_package_requires_it()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IProvider>("keyed", new PlainProvider());
        var keyed = Assert.Single(services);

        ApplicationVirtualPathFixComposer.Decorate<IProvider>(services, false, (_, native) => new WrappedProvider(native));
        Assert.Same(keyed, Assert.Single(services));

        var error = Assert.Throws<InvalidOperationException>(
            () => ApplicationVirtualPathFixComposer.Decorate<IProvider>(services, true, (_, native) => new WrappedProvider(native)));
        Assert.Contains(nameof(IProvider), error.Message, StringComparison.Ordinal);
        Assert.Same(keyed, Assert.Single(services));
    }

    private interface IProvider { }
    private sealed record WrappedProvider(IProvider Native) : IProvider;
    private sealed class PlainProvider : IProvider { }
    private sealed class AsyncProvider : IProvider, IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Checks that the package's classes implement every member of their Umbraco interfaces themselves, so a decorator
    /// forwards each call to the service it wraps. It also confirms that the detection finds a member left to its
    /// default body.
    /// </summary>
    [Fact]
    public void Umbraco_interface_members_are_implemented_rather_than_defaulted()
    {
        // Umbraco adds interface members with default bodies, as it added IForgotPasswordUriProvider's
        // CanCreateForgotPasswordUriAsync in 18.3. A decorator written before such a member still compiles, but it
        // runs the default body instead of forwarding to the service it wraps.
        var defaulted = typeof(ApplicationVirtualPathFixComposer).Assembly.GetTypes()
            .SelectMany(type => DefaultedMembers(type, service => service.Namespace?.StartsWith("Umbraco.", StringComparison.Ordinal) == true));
        Assert.Empty(defaulted);
        // Confirm that the detection finds a member left to its default body.
        Assert.Equal(["Partial: IExample.Added"], DefaultedMembers(typeof(Partial), _ => true));
    }

    /// <summary>
    /// Checks that a forwarding proxy runs the replacement for a named member and passes every other call to the wrapped
    /// service, including a member with a default body, which reaches the service's own implementation. That is the case
    /// of a member Umbraco adds after the package was built.
    /// </summary>
    [Fact]
    public void Forwarding_proxies_pass_every_member_except_replaced_ones()
    {
        var proxy = ForwardingProxy<IForwarded>.Wrap(new Implementation(), new Dictionary<string, Func<object?[], object?>>
        {
            [nameof(IForwarded.Replaced)] = args => $"replaced {args[0]}",
        });
        Assert.Equal("replaced 1", proxy.Replaced(1));
        Assert.Equal("wrapped 2", proxy.Existing(2));
        Assert.Equal("wrapped added", proxy.Added());
    }

    /// <summary>
    /// Checks that an exception from the wrapped service reaches the caller as it was thrown, rather than wrapped in a
    /// <see cref="System.Reflection.TargetInvocationException"/>.
    /// </summary>
    [Fact]
    public void Forwarding_proxies_rethrow_the_wrapped_service_exception()
    {
        var proxy = ForwardingProxy<IForwarded>.Wrap(new Implementation(), new Dictionary<string, Func<object?[], object?>>());
        Assert.Equal("wrapped -1", Assert.Throws<ArgumentOutOfRangeException>(() => proxy.Existing(-1)).ParamName);
    }

    /// <summary>
    /// Lists, as <c>Type: Interface.Member</c>, the members of <paramref name="type"/>'s interfaces selected by
    /// <paramref name="include"/> that run the interface's default body. Abstract and open generic classes, and types
    /// other than classes, have none.
    /// </summary>
    private static IEnumerable<string> DefaultedMembers(Type type, Func<Type, bool> include)
    {
        if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters)
            return [];
        return type.GetInterfaces().Where(include).SelectMany(service =>
        {
            // A member without its own implementation maps to the interface's default body.
            var map = type.GetInterfaceMap(service);
            return map.TargetMethods.Where(method => method.DeclaringType == service).Select(method => $"{type.Name}: {service.Name}.{method.Name}");
        });
    }

    /// <summary>An interface with a member added later with a default body, as Umbraco adds them.</summary>
    private interface IExample
    {
        /// <summary>Stands for a member that existed when the decorator was written.</summary>
        void Existing();

        /// <summary>Stands for a member added later with a default body, which does nothing.</summary>
        void Added() { }
    }

    /// <summary>
    /// Implements only <see cref="IExample.Existing"/>, leaving <see cref="IExample.Added"/> to its default body.
    /// </summary>
    private sealed class Partial : IExample
    {
        /// <summary>Does nothing; the check needs only an implementation to exist.</summary>
        public void Existing() { }
    }

    /// <summary>A service for the forwarding proxy, with a member added later with a default body.</summary>
    internal interface IForwarded
    {
        /// <summary>Stands for the member a decorator replaces.</summary>
        string Replaced(int value);

        /// <summary>Stands for a member the decorator passes on.</summary>
        string Existing(int value);

        /// <summary>Stands for a member added later; its default body returns <c>default</c>.</summary>
        string Added() => "default";
    }

    /// <summary>The wrapped service, which implements every member of <see cref="IForwarded"/>, the later one included.</summary>
    private sealed class Implementation : IForwarded
    {
        /// <summary>Returns <c>wrapped</c> and <paramref name="value"/>; the proxy replaces this member.</summary>
        public string Replaced(int value) => $"wrapped {value}";

        /// <summary>
        /// Returns <c>wrapped</c> and <paramref name="value"/>. Throws <see cref="ArgumentOutOfRangeException"/>, with that
        /// text as its parameter name, when <paramref name="value"/> is negative.
        /// </summary>
        public string Existing(int value)
            => value < 0 ? throw new ArgumentOutOfRangeException($"wrapped {value}") : $"wrapped {value}";

        /// <summary>Returns <c>wrapped added</c>, which shows that the call reached this implementation.</summary>
        public string Added() => "wrapped added";
    }
}
