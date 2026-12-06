using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests;

/// <summary>
/// Covers the framework registration helpers (<c>AddHttpClient</c>, <c>AddTypedClient</c>,
/// <c>AddHostedService</c>, <c>AddDbContext</c>, <c>AddDbContextPool</c>, <c>AddDbContextFactory</c>,
/// <c>AddPooledDbContextFactory</c>) that register services without a lifetime-named method. They are
/// recognised by the bound method's namespace, so a user method of the same name registers nothing.
/// </summary>
public class DiFrameworkRegistrationScannerTests
{
    private const string FrameworkStub = """
        using System;
        public interface IGlobalRepo<T> {}
        public class GlobalRepo<T> : IGlobalRepo<T> {}
        namespace Microsoft.Extensions.Hosting
        {
            public interface IHostedService {}
        }
        namespace Microsoft.EntityFrameworkCore
        {
            public interface IDbContextFactory<T> {}
        }
        namespace Microsoft.Extensions.DependencyInjection
        {
            public interface IServiceCollection {}
            public interface IHttpClientBuilder {}
            public class HttpClient {}
            public class DbContextOptionsBuilder {}
            public enum ServiceLifetime { Singleton, Scoped, Transient }

            public static class FrameworkExtensions
            {
                public static IServiceCollection AddSingleton<TService, TImpl>(this IServiceCollection s) where TImpl : TService => s;
                public static IServiceCollection AddSingleton<TService>(this IServiceCollection s, Func<IServiceProvider, TService> factory) => s;
                public static IHttpClientBuilder AddHttpClient<TClient>(this IServiceCollection s) where TClient : class => null!;
                public static IHttpClientBuilder AddHttpClient<TClient, TImpl>(this IServiceCollection s) where TClient : class where TImpl : class, TClient => null!;
                public static IHttpClientBuilder AddHttpClient(this IServiceCollection s, string name) => null!;
                public static IHttpClientBuilder AddTypedClient<TClient>(this IHttpClientBuilder b) where TClient : class => b;
                public static IHttpClientBuilder AddTypedClient<TClient, TImpl>(this IHttpClientBuilder b) where TClient : class where TImpl : class, TClient => b;
                public static IHttpClientBuilder AddTypedClient<TClient>(this IHttpClientBuilder b, Func<HttpClient, TClient> factory) where TClient : class => b;
                public static IHttpClientBuilder AddTypedClient<TClient>(this IHttpClientBuilder b, Func<HttpClient, IServiceProvider, TClient> factory) where TClient : class => b;
                public static IHttpClientBuilder AddHttpClient<TClient>(this IServiceCollection s, Action<HttpClient> configure) where TClient : class => null!;
                public static IServiceCollection AddHostedService<T>(this IServiceCollection s) where T : class, Microsoft.Extensions.Hosting.IHostedService => s;
                public static IServiceCollection AddDbContext<T>(this IServiceCollection s, Action<DbContextOptionsBuilder>? optionsAction = null, ServiceLifetime contextLifetime = ServiceLifetime.Scoped, ServiceLifetime optionsLifetime = ServiceLifetime.Scoped) where T : class => s;
                public static IServiceCollection AddDbContextPool<T>(this IServiceCollection s, Action<DbContextOptionsBuilder>? o = null, int poolSize = 1024) where T : class => s;
                public static IServiceCollection AddDbContextPool<TService, TImpl>(this IServiceCollection s, Action<DbContextOptionsBuilder>? o = null, int poolSize = 1024) where TImpl : class, TService where TService : class => s;
                public static IServiceCollection AddDbContextFactory<T>(this IServiceCollection s, Action<DbContextOptionsBuilder>? o = null, ServiceLifetime lifetime = ServiceLifetime.Singleton) where T : class => s;
                public static IServiceCollection AddDbContextFactory<T, TFactory>(this IServiceCollection s, Action<DbContextOptionsBuilder>? o = null, ServiceLifetime lifetime = ServiceLifetime.Singleton) where T : class where TFactory : Microsoft.EntityFrameworkCore.IDbContextFactory<T> => s;
                public static IServiceCollection AddPooledDbContextFactory<T>(this IServiceCollection s, Action<DbContextOptionsBuilder>? o = null, int poolSize = 1024) where T : class => s;
                public static IServiceCollection AddDbContext<TService, TImpl>(this IServiceCollection s, Action<DbContextOptionsBuilder>? optionsAction = null, ServiceLifetime contextLifetime = ServiceLifetime.Scoped, ServiceLifetime optionsLifetime = ServiceLifetime.Scoped) where TImpl : class, TService where TService : class => s;
            }
        }
        """;

    private const string Types = """
        namespace Demo;
        public interface IApiClient {}
        public class ApiClient : IApiClient {}
        public class Worker : Microsoft.Extensions.Hosting.IHostedService {}
        public class AppDbContext {}
        public interface IAppDb {}
        public class AppDb : IAppDb {}
        public class AppDbFactory : Microsoft.EntityFrameworkCore.IDbContextFactory<AppDbContext> {}
        public interface IRepo<T> {}
        public class Item {}
        public class Repo<T> : IRepo<T> {}
        public class Outer<T> { public class Inner {} }
        """;

    /// <param name="frameworkVersion">
    /// The assembly version the stubs compile into, for rules that depend on the EF Core version
    /// the call binds to. Empty leaves the compilation at 0.0.0.0.
    /// </param>
    private static IReadOnlyList<DiRegistration> Scan(
        string startupBody, string symbol, string extra = "", string frameworkVersion = "")
    {
        var startup = $$"""
            using Microsoft.Extensions.DependencyInjection;
            namespace Demo;
            public class Startup
            {
                public void Configure(IServiceCollection s)
                {
                    {{startupBody}}
                }
            }
            {{extra}}
            """;
        var assemblyInfo = frameworkVersion.Length == 0
            ? ""
            : $"[assembly: System.Reflection.AssemblyVersion(\"{frameworkVersion}\")]";
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("AssemblyInfo.cs", assemblyInfo), ("Framework.cs", FrameworkStub), ("Types.cs", Types), ("Startup.cs", startup));
        return DiRegistrationScanner.Scan(loaded, resolver, symbol);
    }

    [Fact]
    public void AddHttpClient_single_type_registers_the_client_as_transient()
    {
        var r = Assert.Single(Scan("s.AddHttpClient<ApiClient>();", "ApiClient"));
        Assert.Equal("Demo.ApiClient", r.Service);
        Assert.Equal("Demo.ApiClient", r.Implementation);
        Assert.Equal("Transient", r.Lifetime);
    }

    [Fact]
    public void AddHttpClient_two_types_registers_service_and_implementation()
    {
        var r = Assert.Single(Scan("s.AddHttpClient<IApiClient, ApiClient>();", "IApiClient"));
        Assert.Equal("Demo.IApiClient", r.Service);
        Assert.Equal("Demo.ApiClient", r.Implementation);
        Assert.Equal("Transient", r.Lifetime);
    }

    [Fact]
    public void AddHostedService_registers_IHostedService_as_singleton()
    {
        var r = Assert.Single(Scan("s.AddHostedService<Worker>();", "Worker"));
        Assert.Equal("Microsoft.Extensions.Hosting.IHostedService", r.Service);
        Assert.Equal("Demo.Worker", r.Implementation);
        Assert.Equal("Singleton", r.Lifetime);
    }

    [Fact]
    public void AddDbContext_defaults_to_scoped_and_ignores_the_options_lambda()
    {
        var r = Assert.Single(Scan("s.AddDbContext<AppDbContext>(o => { });", "AppDbContext"));
        Assert.Equal("Demo.AppDbContext", r.Service);
        Assert.Equal("Demo.AppDbContext", r.Implementation);
        Assert.Equal("Scoped", r.Lifetime);
    }

    [Fact]
    public void AddDbContext_uses_the_context_lifetime_argument()
    {
        var r = Assert.Single(Scan(
            "s.AddDbContext<AppDbContext>(null, ServiceLifetime.Singleton, ServiceLifetime.Transient);",
            "AppDbContext"));
        Assert.Equal("Singleton", r.Lifetime);
    }

    [Fact]
    public void AddDbContext_reads_a_named_context_lifetime_not_the_options_lifetime()
    {
        var r = Assert.Single(Scan(
            "s.AddDbContext<AppDbContext>(optionsLifetime: ServiceLifetime.Singleton, contextLifetime: ServiceLifetime.Transient);",
            "AppDbContext"));
        Assert.Equal("Transient", r.Lifetime);
    }

    [Fact]
    public void AddDbContext_with_a_non_constant_context_lifetime_is_not_reported_as_scoped()
    {
        var r = Assert.Single(Scan(
            "var lifetime = ServiceLifetime.Singleton; s.AddDbContext<AppDbContext>(contextLifetime: lifetime);",
            "AppDbContext"));
        Assert.Equal("(unresolved)", r.Lifetime);
    }

    [Fact]
    public void AddDbContext_two_types_registers_service_and_implementation()
    {
        var r = Assert.Single(Scan("s.AddDbContext<IAppDb, AppDb>(o => { });", "IAppDb"));
        Assert.Equal("Demo.IAppDb", r.Service);
        Assert.Equal("Demo.AppDb", r.Implementation);
    }

    [Fact]
    public void User_defined_AddHostedService_registers_nothing()
    {
        const string Own = """
            public static class OwnExtensions
            {
                public static IServiceCollection AddHostedService<T>(this IServiceCollection s) => s;
            }
            """;
        Assert.Empty(Scan("s.AddHostedService<Worker>();", "Worker", Own));
    }

    [Fact]
    public void Non_generic_AddHttpClient_by_name_is_not_a_typed_registration()
    {
        Assert.Empty(Scan("s.AddHttpClient(\"api\");", "ApiClient"));
    }

    [Fact]
    public void Generic_service_is_found_by_its_simple_name()
    {
        var r = Assert.Single(Scan("s.AddSingleton<IRepo<Item>, Repo<Item>>();", "IRepo"));
        Assert.Equal("Demo.IRepo<Demo.Item>", r.Service);
    }

    [Fact]
    public void Generic_service_with_nested_generic_argument_is_found_by_its_simple_name()
    {
        var r = Assert.Single(Scan(
            "s.AddSingleton<IRepo<System.Collections.Generic.List<Item>>, Repo<System.Collections.Generic.List<Item>>>();",
            "IRepo"));
        Assert.Equal("Demo.IRepo<System.Collections.Generic.List<Demo.Item>>", r.Service);
    }

    [Fact]
    public void Generic_service_is_found_by_its_fully_qualified_name()
    {
        Assert.Single(Scan("s.AddSingleton<IRepo<Item>, Repo<Item>>();", "Demo.IRepo<Demo.Item>"));
    }

    private const string Factory = "Microsoft.EntityFrameworkCore.IDbContextFactory<Demo.AppDbContext>";

    [Fact]
    public void AddDbContextPool_registers_the_context_as_scoped()
    {
        var r = Assert.Single(Scan("s.AddDbContextPool<AppDbContext>(o => { });", "AppDbContext"));
        Assert.Equal("Demo.AppDbContext", r.Service);
        Assert.Equal("Demo.AppDbContext", r.Implementation);
        Assert.Equal("Scoped", r.Lifetime);
    }

    [Fact]
    public void AddDbContextPool_two_types_registers_service_and_implementation()
    {
        var r = Assert.Single(Scan("s.AddDbContextPool<IAppDb, AppDb>(o => { });", "IAppDb"));
        Assert.Equal("Demo.IAppDb", r.Service);
        Assert.Equal("Demo.AppDb", r.Implementation);
        Assert.Equal("Scoped", r.Lifetime);
    }

    [Fact]
    public void AddDbContextFactory_registers_the_factory_as_singleton_by_default()
    {
        var r = Assert.Single(Scan("s.AddDbContextFactory<AppDbContext>(o => { });", "IDbContextFactory"));
        Assert.Equal(Factory, r.Service);
        Assert.Equal(Factory, r.Implementation);
        Assert.Equal("Singleton", r.Lifetime);
    }

    [Fact]
    public void AddDbContextFactory_also_registers_the_context_as_scoped_by_default()
    {
        var r = Assert.Single(Scan("s.AddDbContextFactory<AppDbContext>(o => { });", "AppDbContext"));
        Assert.Equal("Demo.AppDbContext", r.Service);
        Assert.Equal("Demo.AppDbContext", r.Implementation);
        Assert.Equal("Scoped", r.Lifetime);
    }

    [Fact]
    public void AddDbContextFactory_transient_lifetime_applies_to_factory_and_context()
    {
        const string Call = "s.AddDbContextFactory<AppDbContext>(lifetime: ServiceLifetime.Transient);";
        Assert.Equal("Transient", Assert.Single(Scan(Call, "IDbContextFactory")).Lifetime);
        Assert.Equal("Transient", Assert.Single(Scan(Call, "AppDbContext")).Lifetime);
    }

    [Fact]
    public void AddDbContextFactory_scoped_lifetime_applies_to_factory_and_context()
    {
        const string Call = "s.AddDbContextFactory<AppDbContext>(null, ServiceLifetime.Scoped);";
        Assert.Equal("Scoped", Assert.Single(Scan(Call, "IDbContextFactory")).Lifetime);
        Assert.Equal("Scoped", Assert.Single(Scan(Call, "AppDbContext")).Lifetime);
    }

    [Fact]
    public void AddDbContextFactory_with_a_non_constant_lifetime_is_unresolved_on_both_rows()
    {
        const string Call = "var lifetime = ServiceLifetime.Transient; s.AddDbContextFactory<AppDbContext>(lifetime: lifetime);";
        Assert.Equal("(unresolved)", Assert.Single(Scan(Call, "IDbContextFactory")).Lifetime);
        Assert.Equal("(unresolved)", Assert.Single(Scan(Call, "AppDbContext")).Lifetime);
    }

    [Fact]
    public void AddDbContextFactory_two_types_names_the_factory_implementation()
    {
        var r = Assert.Single(Scan("s.AddDbContextFactory<AppDbContext, AppDbFactory>();", "IDbContextFactory"));
        Assert.Equal(Factory, r.Service);
        Assert.Equal("Demo.AppDbFactory", r.Implementation);
        Assert.Equal("Singleton", r.Lifetime);
    }

    [Fact]
    public void AddPooledDbContextFactory_before_EF_Core_10_registers_only_the_factory_as_singleton()
    {
        const string Call = "s.AddPooledDbContextFactory<AppDbContext>(o => { });";
        var r = Assert.Single(Scan(Call, "IDbContextFactory", frameworkVersion: "9.0.0.0"));
        Assert.Equal(Factory, r.Service);
        Assert.Equal(Factory, r.Implementation);
        Assert.Equal("Singleton", r.Lifetime);
        Assert.Empty(Scan(Call, "AppDbContext", frameworkVersion: "9.0.0.0"));
    }

    [Fact]
    public void AddPooledDbContextFactory_from_EF_Core_10_also_registers_the_context_as_scoped()
    {
        const string Call = "s.AddPooledDbContextFactory<AppDbContext>(o => { });";
        Assert.Equal("Singleton", Assert.Single(Scan(Call, "IDbContextFactory", frameworkVersion: "10.0.0.0")).Lifetime);
        var context = Assert.Single(Scan(Call, "AppDbContext", frameworkVersion: "10.0.0.0"));
        Assert.Equal("Demo.AppDbContext", context.Service);
        Assert.Equal("Demo.AppDbContext", context.Implementation);
        Assert.Equal("Scoped", context.Lifetime);
    }

    [Fact]
    public void AddDbContext_two_types_also_registers_the_implementation_at_the_context_lifetime()
    {
        var rows = Scan("s.AddDbContext<IAppDb, AppDb>(contextLifetime: ServiceLifetime.Transient);", "AppDb");
        Assert.Equal(2, rows.Count);
        var own = Assert.Single(rows, r => r.Service == "Demo.AppDb");
        Assert.Equal("Demo.AppDb", own.Implementation);
        Assert.Equal("Transient", own.Lifetime);
    }

    [Fact]
    public void AddDbContextPool_two_types_also_registers_the_implementation_as_scoped()
    {
        var rows = Scan("s.AddDbContextPool<IAppDb, AppDb>(o => { });", "AppDb");
        Assert.Equal(2, rows.Count);
        var own = Assert.Single(rows, r => r.Service == "Demo.AppDb");
        Assert.Equal("Demo.AppDb", own.Implementation);
        Assert.Equal("Scoped", own.Lifetime);
    }

    [Fact]
    public void Array_of_a_generic_service_is_not_found_by_the_element_simple_name()
    {
        Assert.Empty(Scan("s.AddSingleton<IRepo<Item>[]>(sp => null!);", "IRepo"));
    }

    [Fact]
    public void Named_AddHttpClient_with_AddTypedClient_registers_the_client_as_transient()
    {
        var r = Assert.Single(Scan("s.AddHttpClient(\"api\").AddTypedClient<ApiClient>();", "ApiClient"));
        Assert.Equal("Demo.ApiClient", r.Service);
        Assert.Equal("Demo.ApiClient", r.Implementation);
        Assert.Equal("Transient", r.Lifetime);
    }

    [Theory]
    [InlineData("http => new ApiClient()")]
    [InlineData("(http, sp) => new ApiClient()")]
    public void AddTypedClient_factory_registers_the_constructed_implementation(string factory)
    {
        var r = Assert.Single(Scan($"s.AddHttpClient(\"api\").AddTypedClient<IApiClient>({factory});", "ApiClient"));
        Assert.Equal("Demo.IApiClient", r.Service);
        Assert.Equal("Demo.ApiClient", r.Implementation);
        Assert.Equal("Transient", r.Lifetime);
    }

    [Fact]
    public void AddTypedClient_factory_that_is_not_a_new_is_unresolved()
    {
        var r = Assert.Single(Scan("s.AddHttpClient(\"api\").AddTypedClient<IApiClient>(http => Maker.Make());", "IApiClient",
            "public static class Maker { public static IApiClient Make() => new ApiClient(); }"));
        Assert.Equal("(factory)", r.Implementation);
    }

    // A configure delegate is not a factory: the client still registers itself.
    [Fact]
    public void AddHttpClient_with_configure_delegate_registers_the_client_itself()
    {
        var r = Assert.Single(Scan("s.AddHttpClient<ApiClient>(c => { });", "ApiClient"));
        Assert.Equal("Demo.ApiClient", r.Implementation);
    }

    [Fact]
    public void Global_generic_service_is_found_by_its_exact_name()
    {
        var r = Assert.Single(Scan("s.AddSingleton<IGlobalRepo<int>, GlobalRepo<int>>();", "IGlobalRepo<int>"));
        Assert.Equal("IGlobalRepo<int>", r.Service);
    }

    [Fact]
    public void AddTypedClient_two_types_registers_service_and_implementation()
    {
        var r = Assert.Single(Scan("s.AddHttpClient(\"api\").AddTypedClient<IApiClient, ApiClient>();", "IApiClient"));
        Assert.Equal("Demo.IApiClient", r.Service);
        Assert.Equal("Demo.ApiClient", r.Implementation);
        Assert.Equal("Transient", r.Lifetime);
    }

    [Fact]
    public void User_defined_AddTypedClient_registers_nothing()
    {
        const string Own = """
            public static class OwnExtensions
            {
                public static IHttpClientBuilder AddTypedClient<T>(IHttpClientBuilder b) => b;
            }
            """;
        Assert.Empty(Scan("OwnExtensions.AddTypedClient<ApiClient>(s.AddHttpClient(\"api\"));", "ApiClient", Own));
    }

    [Fact]
    public void Anonymous_type_service_does_not_break_a_simple_name_query()
    {
        Assert.Empty(Scan("s.AddSingleton(sp => new { A = 1 });", "ApiClient"));
    }

    [Fact]
    public void Nested_type_of_a_generic_is_found_by_its_own_name_not_its_outer_name()
    {
        const string Call = "s.AddSingleton<Outer<int>.Inner, Outer<int>.Inner>();";
        var r = Assert.Single(Scan(Call, "Inner"));
        Assert.Equal("Demo.Outer<int>.Inner", r.Service);
        Assert.Empty(Scan(Call, "Outer"));
    }

    [Fact]
    public void Tuple_service_is_not_found_by_a_type_inside_it()
    {
        Assert.Empty(Scan("s.AddSingleton<(ApiClient, System.Collections.Generic.List<int>)>(sp => default);", "List"));
    }
}
