using Orkeon.Application.Configuration;
using Microsoft.Extensions.AI;
using Orkeon.Application.Common.CQRS;
using Orkeon.Application.Execution;
using Orkeon.Application.Interfaces.Ports;
using Orkeon.Application.Interfaces.Services;
using Orkeon.Application.Agent;
using Orkeon.Application.Crew;
using Orkeon.Application.Memory;
using Orkeon.Application.Services.Memory;
using Orkeon.Application.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using System.Reflection;

namespace Orkeon.Application.DependencyInjection;

/// <summary>
/// Extension methods for registering Application services.
/// </summary>
public static class ServiceCollectionExtensions
{
    private static readonly Type s_commandHandlerInterface = typeof(ICommandHandler<,>);
    private static readonly Type s_queryHandlerInterface = typeof(IQueryHandler<,>);
    private static readonly Type s_validatorInterface = typeof(ICommandValidator<>);
    private static readonly Type s_domainEventHandlerInterface = typeof(Domain.SharedKernel.Events.IDomainEventHandler<>);

    /// <summary>
    /// Adds Orkeon Application layer services.
    /// </summary>
    public static IServiceCollection AddOrkeonApplication(this IServiceCollection services)
    {
        // CQRS handlers (auto-scanned from assembly)
        services.AddCqrsHandlers();

        // Command validators (auto-scanned from assembly)
        services.AddCommandValidators();

        // Domain event handlers (auto-scanned from assembly)
        services.AddDomainEventHandlers();

        // Agent execution service and dependencies
        services.AddScoped<IAgentExecutionService, AgentExecutionService>();
        services.RegisterDeliverableResolvers();
        services.RegisterToolInvocationPipeline();
        services.RegisterExecutionOrchestrator();
        // One resolver per host; its warnings (the circuit off, an empty library) are said once per run, held by the
        // run's SystemOneRunScope (#434). Its settings are bound by AddOrkeonInfrastructure; without them, the defaults.
        services.TryAddSingleton(sp => sp.GetService<Domain.FileSystem.IFileSystemService>() is { } fileSystem
            ? new Crew.Skills.AgentSkillsResolver(
                fileSystem,
                sp,
                sp.GetService<IOptions<Crew.Skills.AgentSkillsOptions>>()?.Value ?? new Crew.Skills.AgentSkillsOptions(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Crew.Skills.AgentSkillsResolver>>())
            : null!);
        // One router per host. Its warnings, about a circuit that is off or a missing ladder, are said once per run
        // and held by the run's System One run scope, see issue 434. AddOrkeonInfrastructure binds its ladder and
        // its thinking levels, see issue 439. Without them there is no ladder, an auto task runs on the default
        // profile, and the three default levels apply.
        services.TryAddSingleton(sp => new Crew.Routing.AgentProfileRouter(
            sp,
            sp.GetService<IOptions<Crew.Routing.AgentRouteOptions>>()?.Value ?? new Crew.Routing.AgentRouteOptions(),
            sp.GetService<IOptions<Crew.Routing.AgentEffortOptions>>()?.Value ?? new Crew.Routing.AgentEffortOptions(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Crew.Routing.AgentProfileRouter>>()));
        // ctx.llm.pick (#460): System One's profile and thinking-level pick for a script that runs no task, the
        // router's per call. Scoped: it follows the run scope's decision circuit (#431) and tells the run's observer.
        services.TryAddScoped<Crew.Routing.ISystemOnePicker>(sp => new Crew.Routing.SystemOnePicker(
            sp.GetRequiredService<Crew.Routing.AgentProfileRouter>(),
            sp.GetService<Interfaces.Ports.ILlmProfileRegistry>(),
            sp.GetService<IAgentRouteObserver>(),
            sp.GetService<Crew.Execution.DecisionCircuitOverride>()?.Circuit));
        // The pruning of older read-tool results before compaction (#434), first of the pressure stages. Scoped: it
        // follows the run scope's decision circuit (#431); the circuit-off warning is said once per run. Its
        // settings are bound by AddOrkeonInfrastructure; without them, the defaults (off).
        services.TryAddScoped(
            sp => new Crew.Compaction.ToolResultPruningStage(
                sp,
                sp.GetService<IOptions<Crew.Compaction.ToolResultPruningOptions>>()?.Value ?? new Crew.Compaction.ToolResultPruningOptions(),
                sp.GetService<Crew.Execution.DecisionCircuitOverride>()?.Circuit,
                sp.GetService<IAgentPruneObserver>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Crew.Compaction.ToolResultPruningStage>>()));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Crew.Compaction.IContextPressureStage, Crew.Compaction.ToolResultPruningStage>(
            sp => sp.GetRequiredService<Crew.Compaction.ToolResultPruningStage>()));
        // The same stage is the pruning a script's act asks for (#461): one instance per scope, its circuit and its
        // once-per-run warning shared with the crew loops of that scope.
        services.TryAddScoped<Crew.Compaction.IConversationPruner>(sp => sp.GetRequiredService<Crew.Compaction.ToolResultPruningStage>());
        services.AddScoped<ICallbackOrchestrator, CallbackOrchestrator>();
        services.AddScoped<IMemoryCoordinator, MemoryCoordinator>();

        // Memory services
        services.AddSingleton<Memory.CrewMemoryProviderRegistry>();
        services.AddSingleton<IMemoryService, MemoryService>();
        services.AddScoped<IMemorySearchService, MemorySearchService>();

        return services;
    }

    /// <summary>
    /// Adds Orkeon Application layer with custom configuration. <paramref name="configure"/> is
    /// registered as is (GAP-37): it composes with a <c>Configure&lt;OrkeonApplicationOptions&gt;</c>
    /// registered before or after it, each applied in registration order.
    /// </summary>
    public static IServiceCollection AddOrkeonApplication(
        this IServiceCollection services,
        Action<OrkeonApplicationOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        services.Configure(configure);

        // Delegate every shared registration (CQRS handlers, validators, domain event
        // handlers, execution pipeline, memory services) to the base
        // overload so the registration block lives in exactly one place.
        return services.AddOrkeonApplication();
    }

    /// <summary>
    /// Registers the <see cref="Crew.DeliverableResolvers.IDeliverableResolver"/> implementations
    /// and the <see cref="Crew.DeliverableResolvers.IDeliverableResolverFactory"/>. Each resolver
    /// depends on <see cref="Domain.FileSystem.IFileSystemService"/>, which must be registered
    /// by the host (runner / web app) before the crew factory is invoked.
    /// </summary>
    private static IServiceCollection RegisterDeliverableResolvers(this IServiceCollection services)
    {
        // TryAddEnumerable so a double invocation of AddOrkeonApplication does not
        // register the same resolver implementations twice (ANT-012).
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Crew.DeliverableResolvers.IDeliverableResolver, Crew.DeliverableResolvers.FinalMessageResolver>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Crew.DeliverableResolvers.IDeliverableResolver, Crew.DeliverableResolvers.StructuredOutputResolver>());
        services.TryAddScoped<Crew.DeliverableResolvers.IDeliverableResolverFactory, Crew.DeliverableResolvers.DeliverableResolverFactory>();
        return services;
    }

    /// <summary>
    /// Registers the single tool-invocation point every agent loop calls tools through
    /// (GAP-09). Its guardian, result sanitizer and audit logger are optional: they come from
    /// <c>AddOrkeonInfrastructure()</c>, in either registration order — the factory resolves
    /// them on first use.
    /// </summary>
    private static IServiceCollection RegisterToolInvocationPipeline(this IServiceCollection services)
    {
        services.TryAddSingleton<Interfaces.Security.IToolInvocationPipeline>(sp =>
            new Services.Security.ToolInvocationPipeline(
                sp.GetService<Interfaces.Security.IGuardianPipeline>(),
                sp.GetService<Interfaces.Security.IToolResultSanitizer>(),
                sp.GetService<Interfaces.Security.IAuditLogger>(),
                sp.GetService<Microsoft.Extensions.Logging.ILogger<Services.Security.ToolInvocationPipeline>>(),
                limits: null,
                permissionGate: sp.GetService<Interfaces.Security.IPermissionGate>(),
                options: new Services.Security.ToolInvocationPipelineOptions
                {
                    ApprovalChannel = sp.GetService<Interfaces.Security.IToolApprovalChannel>(),
                    DefaultMode = DefaultPermissionMode(sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>()),
                    RunScope = sp.GetService<Interfaces.Services.IRunScope>(),
                }));
        return services;
    }

    // Orkeon:Security:PermissionGate:DefaultMode, the mode of an agent that declares none; an unset
    // key is "default", and a value that names no mode is refused by the settings shape at start.
    private static Orkeon.Domain.Security.PermissionMode DefaultPermissionMode(Microsoft.Extensions.Configuration.IConfiguration? configuration) =>
        Orkeon.Domain.Security.PermissionModes.TryParse(
            configuration?.GetSection("Orkeon:Security:PermissionGate")["DefaultMode"], out var mode)
            ? mode
            : Orkeon.Domain.Security.PermissionMode.Default;

    /// <summary>
    /// Registers the <see cref="IExecutionOrchestrator"/> with a factory that prefers
    /// <see cref="IChatClient"/> when available and falls back to the
    /// <see cref="IBasicLlmProvider"/>-only constructor. The host's clock and per-agent cap reach the
    /// agents' request windows from here (GAP-38); the host's limiter is applied at the entrance of
    /// each provider, never by the orchestrator.
    /// </summary>
    /// <remarks>
    /// Extracted from both <see cref="AddOrkeonApplication(IServiceCollection)"/> overloads
    /// to eliminate duplicate factory logic (DRY — AUDIT-P2-02).
    /// </remarks>
    private static IServiceCollection RegisterExecutionOrchestrator(this IServiceCollection services)
    {
        services.AddScoped<IExecutionOrchestrator>(sp =>
        {
            var logger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ExecutionOrchestrator>>();
            var llmProvider = sp.GetRequiredService<IBasicLlmProvider>();
            var chatClient = sp.GetService<IChatClient>();
            // Resolve optional native tool calling dependencies
            var fullProvider = sp.GetService<Domain.SharedKernel.ILlmProvider>();
            var toolCallingStrategy = sp.GetService<Interfaces.LLM.IToolCallingStrategy>();

            var deliverableFactory = sp.GetService<Crew.DeliverableResolvers.IDeliverableResolverFactory>();
            var fileSystem = sp.GetRequiredService<Domain.FileSystem.IFileSystemService>();

            var verboseLogger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger(Crew.Execution.ExecutionLogCategories.Verbose);

            ExecutionOrchestrator orchestrator;
            if (chatClient != null)
            {
                // A tool the container withholds resolves to null (a dropped plugin tool, system_one_decide
                // with the decision circuit off): skipped.
                var tools = sp.GetServices<Domain.Tools.IBaseTool>().OfType<Domain.Tools.IBaseTool>().ToList();
                var validationPipeline = sp.GetService<IOutputValidationPipeline>();
                var parserFactory = sp.GetService<IOutputParserFactory>();
                // The full constructor — native tool calling, deliverables — whenever output validation
                // is registered. It used to also require a rate limiter, which the orchestrator no
                // longer takes (GAP-38): the limiter is applied at the providers' entrance.
                orchestrator = validationPipeline != null && parserFactory != null
                    ? new ExecutionOrchestrator(logger, llmProvider, chatClient, tools, validationPipeline, parserFactory, fullProvider, toolCallingStrategy, deliverableFactory, fileSystem, verboseLogger)
                    : new ExecutionOrchestrator(logger, llmProvider, chatClient, tools, fileSystem, verboseLogger);
            }
            else
            {
                orchestrator = new ExecutionOrchestrator(logger, llmProvider, verboseLogger);
            }

            // RAG-03/C4 — optional knowledge augmentation: hosts without the RAG
            // subsystem get null here and prompt composition stays unchanged. With it,
            // the augmenter is resolved at the first agent that carries a knowledge
            // attachment (GAP-02): every runner registers the subsystem, and a crew
            // without knowledge: must not pay for it. Its configuration is judged at the
            // host's start (GAP-40): a value it cannot read is refused there, and nothing
            // is built before the first use.
            orchestrator.KnowledgeAugmenter = DeferredKnowledgeContextAugmenter.For(sp);

            // GAP-09 — the input phase and the single tool-invocation point. Both are on by
            // default once the infrastructure registers the guardian (Orkeon:Guardian:Enabled).
            orchestrator.Guardian = sp.GetService<Interfaces.Security.IGuardianPipeline>();
            orchestrator.ToolInvocation = sp.GetService<Interfaces.Security.IToolInvocationPipeline>();
            orchestrator.ToolLimits = sp.GetService<Microsoft.Extensions.Options.IOptions<Orkeon.Domain.Tools.ToolResultLimitsOptions>>();

            // GAP-06 — each tool call of the agent loops reaches the ICallbackHandler
            // registrations as a step (OnStepStartedAsync / OnStepCompletedAsync).
            orchestrator.Callbacks = sp.GetService<ICallbackOrchestrator>();

            // GAP-17 — the host's named LLM profiles: an agent or a task naming one runs on its
            // provider; every other one stays on the default resolved above.
            orchestrator.LlmProfiles = sp.GetService<Interfaces.Ports.ILlmProfileRegistry>();
            orchestrator.MemoryRegistry = sp.GetService<Memory.CrewMemoryProviderRegistry>();
            // The conversation's compaction (#432): the settings and the window together, or the trim alone.
            orchestrator.CompactionOptions = sp.GetService<IOptions<Crew.Compaction.ContextCompactionOptions>>()?.Value;
            orchestrator.ContextWindows = sp.GetService<IContextWindowResolver>();
            orchestrator.TokenCounter = sp.GetService<Domain.SharedKernel.ITokenCounter>();
            orchestrator.CompactionObserver = sp.GetService<IAgentCompactionObserver>();
            orchestrator.ContextPressureStages = sp.GetServices<Crew.Compaction.IContextPressureStage>().ToList();
            // An agent's skills (#434): read through the VFS, an auto pick asked of the decision model.
            orchestrator.SkillsResolver = sp.GetService<Crew.Skills.AgentSkillsResolver>();
            orchestrator.SkillsObserver = sp.GetService<IAgentSkillsObserver>();
            // An agent on llm.profile: auto (#434): System One picks the profile of each of its tasks.
            orchestrator.ProfileRouter = sp.GetService<Crew.Routing.AgentProfileRouter>();
            orchestrator.RouteObserver = sp.GetService<IAgentRouteObserver>();
            orchestrator.ScopeCircuit = sp.GetService<Crew.Execution.DecisionCircuitOverride>()?.Circuit;

            // GAP-32 — a host that renders the model's text as it arrives (orkeon run --stream, the
            // REPL's console) gets every agent turn streamed to it, not only ctx.llm.* calls.
            orchestrator.DeltaSink = sp.GetService<Interfaces.Ports.ILlmDeltaSink>();

            // FWK-20 — a host that registered DLP (AddOrkeonDlp): the arguments of a streamed tool call
            // are scanned whole by the external-output interceptor, never fragment by fragment.
            orchestrator.ToolCallDlp = Crew.ToolCallDeltaDlp.From(sp);

            // GAP-38 — each agent's request window: the host's clock, and its per-agent cap when the
            // host configures RateLimiting (every shipped host, through AddOrkeonInfrastructure).
            orchestrator.TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System;
            orchestrator.AgentRequestsPerMinute = HostAgentRequestsPerMinute(sp);
            return orchestrator;
        });
        return services;
    }

    /// <summary>
    /// The host's per-agent cap (<c>RateLimiting:AgentRequestsPerMinute</c>), read by the execution
    /// orchestrator and the manager (GAP-38); null when the host registers no <c>RateLimiting</c>
    /// options — a container that never asked for the host's limits gets none. The decision relay's calls wait
    /// under the same cap (#430).
    /// </summary>
    /// <param name="services">The container.</param>
    /// <returns>The cap, or null.</returns>
    public static int? HostAgentRequestsPerMinute(IServiceProvider services) =>
        services.GetService<IConfigureOptions<RateLimitingOptions>>() is null
            ? null
            : services.GetService<IOptions<RateLimitingOptions>>()?.Value.AgentRequestsPerMinute;

    /// <summary>
    /// Registers all ICommandHandler and IQueryHandler implementations from the Application assembly.
    /// Command handlers are decorated with <see cref="UnitOfWorkCommandHandler{TCommand,TResponse}"/>
    /// so that <see cref="IUnitOfWork.SaveChangesAsync"/> is called after every command.
    /// When a <see cref="ICommandValidator{TCommand}"/> exists for the command type, the handler is
    /// further decorated with <see cref="ValidatingCommandHandler{TCommand,TResponse}"/> as the
    /// outermost decorator: ValidatingCommandHandler → UnitOfWorkCommandHandler → concrete handler.
    /// </summary>
    private static IServiceCollection AddCqrsHandlers(this IServiceCollection services)
    {
        var assembly = typeof(ServiceCollectionExtensions).Assembly;

        // Pre-build a set of command types that have a registered validator so we can decide
        // at registration time whether to wrap with ValidatingCommandHandler.
        var commandTypesWithValidators = BuildCommandTypesWithValidators(assembly);

        foreach (var type in assembly.GetTypes().Where(t => !t.IsAbstract && !t.IsInterface))
        {
            RegisterHandlersForType(services, type, commandTypesWithValidators);
        }

        return services;
    }

    private static void RegisterHandlersForType(
        IServiceCollection services,
        Type type,
        HashSet<Type> commandTypesWithValidators)
    {
        foreach (var iface in type.GetInterfaces().Where(i => i.IsGenericType))
        {
            var genericDef = iface.GetGenericTypeDefinition();

            if (genericDef == s_queryHandlerInterface)
            {
                // Query handlers — register directly, no UoW decoration needed.
                services.AddScoped(iface, type);
            }
            else if (genericDef == s_commandHandlerInterface)
            {
                RegisterCommandHandler(services, type, iface, commandTypesWithValidators);
            }
        }
    }

    private static void RegisterCommandHandler(
        IServiceCollection services,
        Type concreteHandlerType,
        Type iface,
        HashSet<Type> commandTypesWithValidators)
    {
        // Register the concrete type, then decorate with UnitOfWorkCommandHandler
        // so SaveChangesAsync is called after every command (dispatching domain events).
        // If a validator exists for this command, also wrap with
        // ValidatingCommandHandler as the outermost decorator.
        services.AddScoped(concreteHandlerType);

        var commandType = iface.GetGenericArguments()[0];
        var responseType = iface.GetGenericArguments()[1];
        var uowDecoratorType = typeof(UnitOfWorkCommandHandler<,>).MakeGenericType(commandType, responseType);

        if (commandTypesWithValidators.Contains(commandType))
        {
            RegisterCommandHandlerWithValidation(services, iface, concreteHandlerType, uowDecoratorType, commandType, responseType);
        }
        else
        {
            RegisterCommandHandlerWithUoW(services, iface, concreteHandlerType, uowDecoratorType);
        }
    }

    private static void RegisterCommandHandlerWithValidation(
        IServiceCollection services,
        Type iface,
        Type concreteHandlerType,
        Type uowDecoratorType,
        Type commandType,
        Type responseType)
    {
        var validatingDecoratorType = typeof(ValidatingCommandHandler<,>).MakeGenericType(commandType, responseType);
        var validatorInterfaceType = typeof(ICommandValidator<>).MakeGenericType(commandType);

        services.AddScoped(iface, sp =>
        {
            // Inner: concrete handler
            var concreteHandler = sp.GetRequiredService(concreteHandlerType);
            // Middle: UnitOfWork decorator wraps the concrete handler
            var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
            var uowHandler = Activator.CreateInstance(uowDecoratorType, concreteHandler, unitOfWork)!;
            // Outer: ValidatingCommandHandler wraps the UoW handler
            var validator = sp.GetRequiredService(validatorInterfaceType);
            return Activator.CreateInstance(validatingDecoratorType, uowHandler, validator)!;
        });
    }

    private static void RegisterCommandHandlerWithUoW(
        IServiceCollection services,
        Type iface,
        Type concreteHandlerType,
        Type uowDecoratorType)
    {
        services.AddScoped(iface, sp =>
        {
            var inner = sp.GetRequiredService(concreteHandlerType);
            var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
            return Activator.CreateInstance(uowDecoratorType, inner, unitOfWork)!;
        });
    }

    /// <summary>
    /// Scans the assembly for all <see cref="ICommandValidator{TCommand}"/> implementations
    /// and returns the set of command types that have at least one validator.
    /// </summary>
    private static HashSet<Type> BuildCommandTypesWithValidators(Assembly assembly)
    {
        var result = new HashSet<Type>();
        foreach (var (validatorInterface, _) in EnumerateValidatorImplementations(assembly))
        {
            result.Add(validatorInterface.GetGenericArguments()[0]);
        }
        return result;
    }

    /// <summary>
    /// Registers all ICommandValidator implementations from the Application assembly.
    /// </summary>
    private static IServiceCollection AddCommandValidators(this IServiceCollection services)
    {
        var assembly = typeof(ServiceCollectionExtensions).Assembly;
        foreach (var (validatorInterface, implementation) in EnumerateValidatorImplementations(assembly))
        {
            services.AddScoped(validatorInterface, implementation);
        }

        return services;
    }

    /// <summary>
    /// Single assembly scan that yields every concrete <see cref="ICommandValidator{TCommand}"/>
    /// implementation paired with its closed validator interface. Shared by
    /// <see cref="BuildCommandTypesWithValidators"/> and <see cref="AddCommandValidators"/>
    /// to avoid re-scanning the assembly twice with the same predicate.
    /// </summary>
    private static IEnumerable<(Type ValidatorInterface, Type Implementation)> EnumerateValidatorImplementations(Assembly assembly)
    {
        foreach (var type in assembly.GetTypes())
        {
            if (type.IsAbstract || type.IsInterface)
                continue;

            foreach (var iface in type.GetInterfaces())
            {
                if (!iface.IsGenericType)
                    continue;

                if (iface.GetGenericTypeDefinition() == s_validatorInterface)
                {
                    yield return (iface, type);
                }
            }
        }
    }

    /// <summary>
    /// Registers all IDomainEventHandler implementations from the Application assembly.
    /// </summary>
    private static IServiceCollection AddDomainEventHandlers(this IServiceCollection services)
    {
        var assembly = typeof(ServiceCollectionExtensions).Assembly;
        foreach (var type in assembly.GetTypes())
        {
            if (type.IsAbstract || type.IsInterface)
                continue;

            foreach (var iface in type.GetInterfaces())
            {
                if (!iface.IsGenericType)
                    continue;

                if (iface.GetGenericTypeDefinition() == s_domainEventHandlerInterface)
                {
                    services.AddScoped(iface, type);
                }
            }
        }

        return services;
    }
}

