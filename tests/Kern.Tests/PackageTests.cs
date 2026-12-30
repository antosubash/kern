using System.Net;
using System.Text;
using Kern.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class PackageTests
{
    [Fact]
    public async Task Build_RegistersPackageServicesMiddlewareRoutesAndConfiguration()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Inspire:Quote"] = "Keep it simple.",
            })
            .Build();

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            Configuration = config,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new SampleQuotePackage());

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage webResponse = await client.GetAsync(new Uri("/inspire", UriKind.Relative), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, webResponse.StatusCode);
        Assert.Equal("Keep it simple.", await webResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.True(webResponse.Headers.TryGetValues("X-Inspire", out IEnumerable<string>? headerValues));
        Assert.Contains("on", headerValues);

        using HttpResponseMessage apiResponse = await client.GetAsync(new Uri("/api/inspire", UriKind.Relative), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, apiResponse.StatusCode);
        Assert.Equal("Keep it simple.", await apiResponse.Content.ReadAsStringAsync(cancellationToken));

        using HttpResponseMessage bareResponse = await client.GetAsync(new Uri("/webhooks/inspire", UriKind.Relative), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, bareResponse.StatusCode);
        Assert.Equal("bare-ok", await bareResponse.Content.ReadAsStringAsync(cancellationToken));

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Build_DeduplicatesTransitiveSubpackagesAndPrefersTopLevelConfiguration()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        List<string> executionOrder = [];

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };

        // Top-level package configures SharedLeafPackage; ParentPackage also bundles SharedLeafPackage.
        options.Packages.Add(new SharedLeafPackage("from-app", executionOrder));
        options.Packages.Add(new ParentPackage(executionOrder));
        options.Register = app =>
        {
            executionOrder.Add("app-register");
            app.Builder<SharedBuilder>().Entries.Add("from-app-register");
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        SharedBuilder builder = app.Services.GetRequiredService<SharedBuilder>();
        Assert.Equal(["leaf:from-app", "parent", "child", "from-app-register"], builder.Entries);
        Assert.Equal(["leaf:from-app", "parent", "child", "app-register"], executionOrder);

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Build_DoesNotOverwriteExplicitlyRegisteredBuilderService()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        SharedBuilder explicitInstance = new();
        explicitInstance.Entries.Add("explicit");

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureServices = services => services.AddSingleton(explicitInstance),
            Register = static app => app.Builder<SharedBuilder>().Entries.Add("registrar"),
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        SharedBuilder resolved = app.Services.GetRequiredService<SharedBuilder>();
        Assert.Same(explicitInstance, resolved);

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Build_ServesVendorAssetsAndAllowsAppOverrides()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string tempWebRoot = Path.Combine(Path.GetTempPath(), $"kern-assets-{Guid.NewGuid():N}");
        string overrideDir = Path.Combine(tempWebRoot, "vendor", "inspire");
        Directory.CreateDirectory(overrideDir);
        await File.WriteAllTextAsync(
            Path.Combine(tempWebRoot, "vendor", "secret.txt"),
            "top-secret",
            cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(overrideDir, "override.css"),
            "body { color: green; }",
            cancellationToken);

        try
        {
            InMemoryFileProvider packageFiles = new(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["inspire.css"] = "body { color: blue; }",
                ["override.css"] = "body { color: red; }",
            });

            KernOptions options = new()
            {
                EnableStaticAssets = false,
                ConfigureBuilder = builder =>
                {
                    builder.WebHost.UseTestServer();
                    builder.Environment.WebRootPath = tempWebRoot;
                    builder.Environment.WebRootFileProvider = new PhysicalFileProvider(tempWebRoot);
                },
            };
            options.Packages.Add(new AssetPackage("inspire", packageFiles));

            await using WebApplication app = KernApp.Build([], options);
            await app.StartAsync(cancellationToken);

            using HttpClient client = app.GetTestClient();

            using HttpResponseMessage pkgCss = await client.GetAsync(
                new Uri("/vendor/inspire/inspire.css", UriKind.Relative),
                cancellationToken);
            Assert.Equal(HttpStatusCode.OK, pkgCss.StatusCode);
            Assert.Equal("body { color: blue; }", await pkgCss.Content.ReadAsStringAsync(cancellationToken));

            using HttpResponseMessage overriddenCss = await client.GetAsync(
                new Uri("/vendor/inspire/override.css", UriKind.Relative),
                cancellationToken);
            Assert.Equal(HttpStatusCode.OK, overriddenCss.StatusCode);
            Assert.Equal("body { color: green; }", await overriddenCss.Content.ReadAsStringAsync(cancellationToken));

            using HttpResponseMessage encodedTraversal = await client.GetAsync(
                new Uri("/vendor/inspire/%2e%2e/secret.txt", UriKind.Relative),
                cancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, encodedTraversal.StatusCode);

            using HttpResponseMessage backslashTraversal = await client.GetAsync(
                new Uri("/vendor/inspire/%5c..%5csecret.txt", UriKind.Relative),
                cancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, backslashTraversal.StatusCode);

            await app.StopAsync(cancellationToken);
        }
        finally
        {
            if (Directory.Exists(tempWebRoot))
            {
                Directory.Delete(tempWebRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RunAsync_ExecutesPackageCommandsAndAllowsAppOverride()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TestConsole console = new();

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            Console = console,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new SampleQuotePackage());
        options.Commands.Add(new EchoCommand("inspire:quote", "overridden-by-app"));

        IReadOnlyList<IKernCommand> commandsFirst = KernApp.GetAllCommands(options);
        IReadOnlyList<IKernCommand> commandsSecond = KernApp.GetAllCommands(options);
        Assert.Equal(commandsFirst.Select(static c => c.Name), commandsSecond.Select(static c => c.Name));
        Assert.Single(commandsFirst, static c => c.Name == "inspire:quote");

        int exitCode = await KernApp.RunAsync(["inspire:quote"], options, cancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Contains("overridden-by-app", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Build_HandlesCyclicSubpackagesAndMergesOptionsConfiguration()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        List<string> order = [];
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Custom:Flag"] = "enabled" })
            .Build();

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            Configuration = config,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new CyclePackageA(order));

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        Assert.Equal(["cycle-a", "cycle-b"], order);
        Assert.Equal("enabled", app.Services.GetRequiredService<IConfiguration>()["Custom:Flag"]);

        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public void Validate_AggregatesAllCoreAndPackageProblemsAtOnce()
    {
        KernOptions options = new()
        {
            AppName = " ",
            Register = static app =>
            {
                app.Commands(new EchoCommand("app:dup", "from-register"));
                app.Assets("app-ns", new NullFileProvider());
                app.Assets("app-ns", new NullFileProvider());
            },
        };
        options.Commands.Add(new EchoCommand("app:dup", "from-options"));
        options.Commands.Add(new EchoCommand("trailing\n", "bad-newline"));
        options.Packages.Add(null!);
        options.Packages.Add(new BrokenPackage());
        options.Packages.Add(new DuplicateCommandAndAssetPackage("first"));
        options.Packages.Add(new DuplicateCommandAndAssetPackage("second"));
        options.Packages.Add(new SecondaryCollisionPackage());

        KernStartupException exception = Assert.Throws<KernStartupException>(
            () => KernStartupValidator.Validate(options));

        Assert.Contains(exception.Errors, static e => e.Contains("AppName", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Packages[0] must not be null", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("BrokenPackage", StringComparison.Ordinal) && e.Contains("Invalid setting", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Asset namespace 'bad/ns' is invalid", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Asset namespace 'blog\n' is invalid", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("non-null IFileProvider", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Web routes callback must not be null", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("collides with a built-in Kern command", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("duplicates package", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Duplicate command name 'dup:cmd'", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Asset namespace 'shared' is already registered", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("both Options.Register and Options.Commands", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Command name 'trailing\n' is invalid", StringComparison.Ordinal));
        Assert.Contains(exception.Errors, static e => e.Contains("Asset namespace 'app-ns' is already registered", StringComparison.Ordinal));
    }

    private sealed class SampleQuotePackage : IKernPackage
    {
        public void Register(KernPackageRegistrar app)
        {
            string quote = app.Configuration["Inspire:Quote"] ?? "Default quote.";

            app.ConfigureServices(services => services.AddSingleton(new QuoteStore(quote)));
            app.ConfigureMiddleware(webApp =>
            {
                webApp.Use(async (context, next) =>
                {
                    context.Response.Headers["X-Inspire"] = "on";
                    await next();
                });
            });
            app.Web(routes => routes.MapGet("/inspire", (QuoteStore store) => Results.Text(store.Quote)));
            app.Api(routes => routes.MapGet("/inspire", (QuoteStore store) => Results.Text(store.Quote)));
            app.Bare(routes => routes.MapGet("/webhooks/inspire", static () => Results.Text("bare-ok")));
            app.Commands(new EchoCommand("inspire:quote", quote));
        }
    }

    internal sealed record QuoteStore(string Quote);

    private sealed class SharedBuilder
    {
        public List<string> Entries { get; } = [];
    }

    private sealed class SharedLeafPackage(string source, List<string> order) : IKernPackage
    {
        public void Register(KernPackageRegistrar app)
        {
            string marker = $"leaf:{source}";
            order.Add(marker);
            app.Builder<SharedBuilder>().Entries.Add(marker);
        }
    }

    private sealed class ChildPackage(List<string> order) : IKernPackage
    {
        public void Register(KernPackageRegistrar app)
        {
            order.Add("child");
            app.Builder<SharedBuilder>().Entries.Add("child");
            app.Packages(new SharedLeafPackage("from-child", order));
        }
    }

    private sealed class ParentPackage(List<string> order) : IKernPackage
    {
        public void Register(KernPackageRegistrar app)
        {
            order.Add("parent");
            app.Builder<SharedBuilder>().Entries.Add("parent");
            app.Packages(
                new SharedLeafPackage("from-parent", order),
                new ChildPackage(order));
        }
    }

    private sealed class AssetPackage(string assetNamespace, IFileProvider files) : IKernPackage
    {
        public void Register(KernPackageRegistrar app) =>
            app.Assets(assetNamespace, files);
    }

    private sealed class BrokenPackage : IKernPackage
    {
        public void Register(KernPackageRegistrar app)
        {
            app.AddProblem("Invalid setting 'BROKEN_MODE'.");
            app.Assets("bad/ns", null!);
            app.Assets("blog\n", new NullFileProvider());
            app.Commands(new EchoCommand("serve", "invalid"));
            app.Web(null!);
            app.Api(null!);
            app.Bare(null!);
            app.ConfigureBuilder(null!);
            app.ConfigureServices(null!);
            app.ConfigureMiddleware(null!);
            app.OnAfterRegister(null!);
            app.Packages(null!);
            app.Commands(null!);
        }
    }

    private sealed class DuplicateCommandAndAssetPackage(string marker) : IKernPackage
    {
        public void Register(KernPackageRegistrar app)
        {
            app.Commands(new EchoCommand("dup:cmd", marker));
            app.Assets("shared", new NullFileProvider());
        }
    }

    private sealed class SecondaryCollisionPackage : IKernPackage
    {
        public void Register(KernPackageRegistrar app)
        {
            app.Commands(new EchoCommand("dup:cmd", "other"));
            app.Assets("shared", new NullFileProvider());
        }
    }

    private sealed class CyclePackageA(List<string> order) : IKernPackage
    {
        public void Register(KernPackageRegistrar app)
        {
            order.Add("cycle-a");
            app.Packages(new CyclePackageB(order));
        }
    }

    private sealed class CyclePackageB(List<string> order) : IKernPackage
    {
        public void Register(KernPackageRegistrar app)
        {
            order.Add("cycle-b");
            app.Packages(new CyclePackageA(order));
        }
    }

    private sealed class EchoCommand(string name, string message) : IKernCommand
    {
        public string Name => name;

        public string Description => "Echoes a test message.";

        public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken = default)
        {
            context.Console.WriteLine(message);
            return Task.FromResult(0);
        }
    }

    private sealed class InMemoryFileProvider(IReadOnlyDictionary<string, string> files) : IFileProvider
    {
        public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;

        public IFileInfo GetFileInfo(string subpath)
        {
            string normalized = subpath.TrimStart('/');
            return files.TryGetValue(normalized, out string? content)
                ? new InMemoryFileInfo(normalized, content)
                : new NotFoundFileInfo(subpath);
        }

        public IChangeToken Watch(string filter) => NullChangeToken.Singleton;
    }

    private sealed class InMemoryFileInfo(string name, string content) : IFileInfo
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(content);

        public bool Exists => true;

        public long Length => _bytes.Length;

        public string? PhysicalPath => null;

        public string Name => name;

        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;

        public bool IsDirectory => false;

        public Stream CreateReadStream() => new MemoryStream(_bytes, writable: false);
    }
}
