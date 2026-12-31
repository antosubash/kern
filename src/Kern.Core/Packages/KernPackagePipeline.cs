using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Kern.Core;

internal static class KernPackagePipeline
{
    public static KernPackageRegistrationResult Execute(
        KernOptions options,
        IConfiguration configuration,
        IHostEnvironment? environment,
        KernAppRole role = KernAppRole.All)
    {
        KernPackageRegistrar registrar = new(configuration, environment, role);
        List<string> errors = [];
        HashSet<Type> seenTypes = [];
        HashSet<Type> seenTopLevel = [];

        for (int index = 0; index < options.Packages.Count; index++)
        {
            IKernPackage? package = options.Packages[index];
            if (package is not null)
            {
                seenTypes.Add(package.GetType());
            }
        }

        void RunScope(string scopeName, bool isApplication, Action<KernPackageRegistrar> registerAction)
        {
            registrar.BeginScope(scopeName, isApplication);

            try
            {
                registerAction(registrar);
            }
            catch (KernStartupException startupException)
            {
                foreach (string error in startupException.Errors)
                {
                    registrar.AddProblem(error);
                }
            }

            foreach (string problem in registrar.DrainProblems())
            {
                errors.Add($"{scopeName}: {problem}");
            }

            IReadOnlyList<IKernPackage> subpackages = registrar.DrainSubpackages();
            foreach (IKernPackage child in subpackages)
            {
                Type childType = child.GetType();
                if (!seenTypes.Add(childType))
                {
                    continue;
                }

                RunScope($"Package '{FormatPackageName(childType)}'", isApplication: false, child.Register);
            }
        }

        for (int index = 0; index < options.Packages.Count; index++)
        {
            IKernPackage? package = options.Packages[index];
            if (package is null)
            {
                errors.Add($"Packages[{index}] must not be null.");
                continue;
            }

            Type packageType = package.GetType();
            if (!seenTopLevel.Add(packageType))
            {
                errors.Add($"Packages[{index}] duplicates package '{FormatPackageName(packageType)}'.");
                continue;
            }

            RunScope($"Package '{FormatPackageName(packageType)}'", isApplication: false, package.Register);
        }

        if (options.Register is not null)
        {
            RunScope("Options.Register", isApplication: true, options.Register);
        }

        foreach ((string scopeName, Action<KernPackageRegistrar> validate) in registrar.AfterRegisterCallbacks)
        {
            registrar.BeginScope(scopeName, isApplication: false);

            try
            {
                validate(registrar);
            }
            catch (KernStartupException startupException)
            {
                foreach (string error in startupException.Errors)
                {
                    registrar.AddProblem(error);
                }
            }

            foreach (string problem in registrar.DrainProblems())
            {
                errors.Add($"{scopeName}: {problem}");
            }
        }

        return new KernPackageRegistrationResult(registrar, errors);
    }

    public static IConfiguration CreateFallbackConfiguration(KernOptions options)
    {
        if (options.Configuration is not null)
        {
            return options.Configuration;
        }

        return new ConfigurationBuilder()
            .AddEnvironmentVariables()
            .Build();
    }

    private static string FormatPackageName(Type packageType) =>
        packageType.FullName ?? packageType.Name;
}

internal sealed class KernPackageRegistrationResult
{
    public KernPackageRegistrationResult(KernPackageRegistrar registrar, IReadOnlyList<string> errors)
    {
        Registrar = registrar;
        Errors = errors;
    }

    public KernPackageRegistrar Registrar { get; }

    public IReadOnlyList<string> Errors { get; }
}
