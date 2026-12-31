using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Kern.Core;

/// <summary>
/// Collects routes, middleware, services, commands, assets, and typed subsystem builders registered by
/// <see cref="IKernPackage"/> implementations and <see cref="KernOptions.Register"/>.
/// </summary>
public sealed partial class KernPackageRegistrar
{
    private readonly List<Action<WebApplicationBuilder>> _builderCallbacks = [];
    private readonly List<Action<IServiceCollection>> _serviceCallbacks = [];
    private readonly List<Action<WebApplication>> _middlewareCallbacks = [];
    private readonly List<Action<IEndpointRouteBuilder>> _webRoutes = [];
    private readonly List<Action<IEndpointRouteBuilder>> _apiRoutes = [];
    private readonly List<Action<IEndpointRouteBuilder>> _bareRoutes = [];
    private readonly List<IKernCommand> _commands = [];
    private readonly Dictionary<string, int> _commandIndices = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _appCommandNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IFileProvider> _assets = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _appAssetNamespaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Type, object> _builders = [];
    private readonly List<Type> _builderOrder = [];
    private readonly List<(string ScopeName, Action<KernPackageRegistrar> Validate)> _afterRegisterCallbacks = [];
    private readonly List<string> _currentProblems = [];
    private readonly List<IKernPackage> _currentSubpackages = [];

    private bool _isApplication;
    private string _currentScopeName = "Options";

    internal KernPackageRegistrar(
        IConfiguration configuration,
        IHostEnvironment? environment,
        KernAppRole role = KernAppRole.All)
    {
        Configuration = configuration;
        Environment = environment;
        Role = role;
    }

    public IConfiguration Configuration { get; }

    public IHostEnvironment? Environment { get; }

    public KernAppRole Role { get; }

    internal IReadOnlyList<Action<WebApplicationBuilder>> BuilderCallbacks => _builderCallbacks;

    internal IReadOnlyList<Action<IServiceCollection>> ServiceCallbacks => _serviceCallbacks;

    internal IReadOnlyList<Action<WebApplication>> MiddlewareCallbacks => _middlewareCallbacks;

    internal IReadOnlyList<Action<IEndpointRouteBuilder>> WebRoutes => _webRoutes;

    internal IReadOnlyList<Action<IEndpointRouteBuilder>> ApiRoutes => _apiRoutes;

    internal IReadOnlyList<Action<IEndpointRouteBuilder>> BareRoutes => _bareRoutes;

    internal IReadOnlyList<IKernCommand> RegisteredCommands => _commands;

    internal IReadOnlySet<string> AppCommandNames => _appCommandNames;

    internal IReadOnlyDictionary<string, IFileProvider> RegisteredAssets => _assets;

    internal IReadOnlyList<(Type BuilderType, object Instance)> RegisteredBuilders =>
        [.. _builderOrder.Select(type => (type, _builders[type]))];

    internal IReadOnlyList<(string ScopeName, Action<KernPackageRegistrar> Validate)> AfterRegisterCallbacks =>
        _afterRegisterCallbacks;

    public KernPackageRegistrar Packages(params IKernPackage[] packages)
    {
        if (packages is null)
        {
            AddProblem("Packages array must not be null.");
            return this;
        }

        for (int index = 0; index < packages.Length; index++)
        {
            IKernPackage? package = packages[index];
            if (package is null)
            {
                AddProblem($"Sub-package at index {index} must not be null.");
                continue;
            }

            _currentSubpackages.Add(package);
        }

        return this;
    }

    public TBuilder Builder<TBuilder>()
        where TBuilder : class, new()
    {
        Type builderType = typeof(TBuilder);
        if (_builders.TryGetValue(builderType, out object? existing))
        {
            return (TBuilder)existing;
        }

        TBuilder created = new();
        _builders[builderType] = created;
        _builderOrder.Add(builderType);
        return created;
    }

    /// <summary>
    /// Registers a validation callback that runs after all packages and <see cref="KernOptions.Register"/>
    /// have completed, allowing cross-package and deferred option validation to be aggregated at startup.
    /// </summary>
    public KernPackageRegistrar OnAfterRegister(Action<KernPackageRegistrar> validate)
    {
        if (validate is null)
        {
            AddProblem("OnAfterRegister callback must not be null.");
            return this;
        }

        _afterRegisterCallbacks.Add((_currentScopeName, validate));
        return this;
    }

    public KernPackageRegistrar ConfigureBuilder(Action<WebApplicationBuilder> configure)
    {
        if (configure is null)
        {
            AddProblem("ConfigureBuilder callback must not be null.");
            return this;
        }

        _builderCallbacks.Add(configure);
        return this;
    }

    public KernPackageRegistrar ConfigureServices(Action<IServiceCollection> configure)
    {
        if (configure is null)
        {
            AddProblem("ConfigureServices callback must not be null.");
            return this;
        }

        _serviceCallbacks.Add(configure);
        return this;
    }

    public KernPackageRegistrar ConfigureMiddleware(Action<WebApplication> configure)
    {
        if (configure is null)
        {
            AddProblem("ConfigureMiddleware callback must not be null.");
            return this;
        }

        _middlewareCallbacks.Add(configure);
        return this;
    }

    public KernPackageRegistrar Web(Action<IEndpointRouteBuilder> routes)
    {
        if (routes is null)
        {
            AddProblem("Web routes callback must not be null.");
            return this;
        }

        _webRoutes.Add(routes);
        return this;
    }

    public KernPackageRegistrar Api(Action<IEndpointRouteBuilder> routes)
    {
        if (routes is null)
        {
            AddProblem("Api routes callback must not be null.");
            return this;
        }

        _apiRoutes.Add(routes);
        return this;
    }

    public KernPackageRegistrar Bare(Action<IEndpointRouteBuilder> routes)
    {
        if (routes is null)
        {
            AddProblem("Bare routes callback must not be null.");
            return this;
        }

        _bareRoutes.Add(routes);
        return this;
    }

    public KernPackageRegistrar Commands(params IKernCommand[] commands)
    {
        if (commands is null)
        {
            AddProblem("Commands array must not be null.");
            return this;
        }

        for (int index = 0; index < commands.Length; index++)
        {
            IKernCommand? command = commands[index];
            if (command is null)
            {
                AddProblem($"Command at index {index} must not be null.");
                continue;
            }

            if (!KernStartupValidator.TryValidateCommandName(command.Name, out string? nameError))
            {
                AddProblem(nameError!);
                continue;
            }

            if (_commandIndices.TryGetValue(command.Name, out int existingIndex))
            {
                if (_isApplication && _appCommandNames.Add(command.Name))
                {
                    _commands[existingIndex] = command;
                }
                else
                {
                    AddProblem($"Duplicate command name '{command.Name}'.");
                }

                continue;
            }

            _commandIndices[command.Name] = _commands.Count;
            _commands.Add(command);
            if (_isApplication)
            {
                _appCommandNames.Add(command.Name);
            }
        }

        return this;
    }

    public KernPackageRegistrar Assets(string assetNamespace, IFileProvider files)
    {
        bool validNamespace = !string.IsNullOrWhiteSpace(assetNamespace)
            && AssetNamespaceRegex().IsMatch(assetNamespace);

        if (!validNamespace)
        {
            AddProblem(
                $"Asset namespace '{assetNamespace}' is invalid. Expected lowercase letters, digits, '-', or '_', starting with a letter.");
        }

        if (files is null)
        {
            AddProblem($"Asset namespace '{assetNamespace}' must provide a non-null IFileProvider.");
        }

        if (!validNamespace || files is null)
        {
            return this;
        }

        if (_assets.ContainsKey(assetNamespace))
        {
            if (_isApplication && _appAssetNamespaces.Add(assetNamespace))
            {
                _assets[assetNamespace] = files;
            }
            else
            {
                AddProblem($"Asset namespace '{assetNamespace}' is already registered.");
            }

            return this;
        }

        _assets[assetNamespace] = files;
        if (_isApplication)
        {
            _appAssetNamespaces.Add(assetNamespace);
        }

        return this;
    }

    public KernPackageRegistrar AddProblem(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            _currentProblems.Add(message);
        }

        return this;
    }

    internal void BeginScope(string scopeName, bool isApplication)
    {
        _currentScopeName = scopeName;
        _isApplication = isApplication;
        _currentProblems.Clear();
        _currentSubpackages.Clear();
    }

    internal IReadOnlyList<string> DrainProblems()
    {
        if (_currentProblems.Count == 0)
        {
            return [];
        }

        string[] problems = [.. _currentProblems];
        _currentProblems.Clear();
        return problems;
    }

    internal IReadOnlyList<IKernPackage> DrainSubpackages()
    {
        if (_currentSubpackages.Count == 0)
        {
            return [];
        }

        IKernPackage[] subpackages = [.. _currentSubpackages];
        _currentSubpackages.Clear();
        return subpackages;
    }

    [GeneratedRegex(@"^[a-z][a-z0-9_-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex AssetNamespaceRegex();
}
