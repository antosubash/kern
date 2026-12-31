using Kern.AI.Commands;
using Kern.AI.Embeddings;
using Kern.AI.Stores;
using Kern.AI.Tools;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Kern.AI;

public static class KernAIExtensions
{
    public static IServiceCollection AddKernAI(
        this IServiceCollection services,
        Action<KernAIOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        KernAIOptions options = new();
        configure(options);
        KernAIValidator.Validate(options);

        services.AddHttpClient();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton<IKernAgentRegistry>(new KernAgentRegistry(options));
        services.AddSingleton<IKernMcpToolProvider>(sp =>
            new KernMcpToolProvider(
                options,
                sp.GetRequiredService<IHttpClientFactory>(),
                sp,
                sp.GetService<ILoggerFactory>()));

        if (options.ChatClientFactory is not null)
        {
            services.TryAddScoped(options.ChatClientFactory);
        }

        if (options.EmbeddingGeneratorFactory is not null)
        {
            services.TryAddScoped(options.EmbeddingGeneratorFactory);
        }

        if (options.PostgresConnectionString is not null)
        {
            services.AddSingleton<IAgentSessionStore>(sp =>
                new PostgresAgentSessionStore(
                    options.PostgresConnectionString,
                    sp.GetRequiredService<TimeProvider>(),
                    options.UseClientClock));
            services.TryAddSingleton<IKernVectorStore>(sp =>
                new PostgresVectorStore(
                    options.PostgresConnectionString,
                    sp.GetRequiredService<TimeProvider>(),
                    options.UseClientClock));
        }
        else
        {
            services.AddSingleton<IAgentSessionStore>(sp =>
                new InMemoryAgentSessionStore(sp.GetRequiredService<TimeProvider>()));
            services.TryAddSingleton<IKernVectorStore>(static _ => new InMemoryVectorStore());
        }

        return services;
    }

    public static KernOptions AddKernAICommands(this KernOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.Commands.Add(new AIAgentsCommand());
        options.Commands.Add(new AIToolsCommand());
        options.Commands.Add(new AISessionsCommand());

        return options;
    }
}
