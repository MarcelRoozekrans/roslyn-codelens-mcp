using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests;

/// <summary>
/// Covers the framework registration helpers (<c>AddHttpClient</c>, <c>AddHostedService</c>,
/// <c>AddDbContext</c>) that register services without a lifetime-named method. They are
/// recognised by the bound method's namespace, so a user method of the same name registers nothing.
/// </summary>
public class DiFrameworkRegistrationScannerTests
{
    private const string FrameworkStub = """
        using System;
        namespace Microsoft.Extensions.Hosting
        {
            public interface IHostedService {}
        }
        namespace Microsoft.Extensions.DependencyInjection
        {
            public interface IServiceCollection {}
            public interface IHttpClientBuilder {}
            public class DbContextOptionsBuilder {}
            public enum ServiceLifetime { Singleton, Scoped, Transient }

            public static class FrameworkExtensions
            {
                public static IServiceCollection AddSingleton<TService, TImpl>(this IServiceCollection s) where TImpl : TService => s;
                public static IHttpClientBuilder AddHttpClient<TClient>(this IServiceCollection s) where TClient : class => null!;
                public static IHttpClientBuilder AddHttpClient<TClient, TImpl>(this IServiceCollection s) where TClient : class where TImpl : class, TClient => null!;
                public static IHttpClientBuilder AddHttpClient(this IServiceCollection s, string name) => null!;
                public static IServiceCollection AddHostedService<T>(this IServiceCollection s) where T : class, Microsoft.Extensions.Hosting.IHostedService => s;
                public static IServiceCollection AddDbContext<T>(this IServiceCollection s, Action<DbContextOptionsBuilder>? optionsAction = null, ServiceLifetime contextLifetime = ServiceLifetime.Scoped, ServiceLifetime optionsLifetime = ServiceLifetime.Scoped) where T : class => s;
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
        public interface IRepo<T> {}
        public class Item {}
        public class Repo<T> : IRepo<T> {}
        """;

    private static IReadOnlyList<DiRegistration> Scan(string startupBody, string symbol, string extra = "")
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
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Framework.cs", FrameworkStub), ("Types.cs", Types), ("Startup.cs", startup));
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
}
