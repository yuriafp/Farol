using System.Collections.Immutable;
using System.Composition.Convention;
using System.Composition.Hosting;
using System.Reflection;
using Farol.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.MSBuild;

namespace Farol.Engine.CodeActions;

/// <summary>
/// Roslyn's services for every workspace Farol creates, with parts of its own: the services that answer the dialogs of
/// extract interface, pull members up and extract base class, which are Visual Studio's (spec 006, slices 0 and 6), and,
/// outside Windows, the one that says where Roslyn keeps its cache of a solution on disk. There, Roslyn puts what it is
/// about to write for every solution of the process in one shared in-memory database, so two solutions lock each other
/// out and "database table is locked" comes out of a search (spec 006, slice 9): only the first solution gets a cache.
/// All are internal to Roslyn, so they are found and built by reflection, each group on its own. When a Roslyn upgrade
/// breaks the dialogs, only those refactorings fail, with <see cref="Problem"/>; when it breaks the storage, Roslyn's
/// own configuration comes back and <see cref="StorageProblem"/> says why. RoslynHostTests fails on either, the storage
/// outside Windows only.
/// </summary>
internal static class RoslynHost
{
    private const string ExtractInterfaceService = "Microsoft.CodeAnalysis.ExtractInterface.IExtractInterfaceOptionsService";
    private const string PullUpService = "Microsoft.CodeAnalysis.CodeRefactorings.PullMemberUp.Dialog.IPullMemberUpOptionsService";
    private const string ExtractClassService = "Microsoft.CodeAnalysis.ExtractClass.IExtractClassOptionsService";
    private const string StorageConfiguration = "Microsoft.CodeAnalysis.Host.IPersistentStorageConfiguration";
    private const string DefaultStorageConfiguration = "Microsoft.CodeAnalysis.Host.DefaultPersistentStorageConfiguration";

    private static readonly AsyncLocal<Answer?> Current = new();
    private static readonly Lazy<(HostServices Services, string? Problem, string? StorageProblem)> Instance = new(Create);

    /// <summary>What a dialog would answer, given what Roslyn asks: the type of the answer, and the arguments.</summary>
    public delegate object? Answer(Type answer, object?[] asked);

    public static HostServices Services => Instance.Value.Services;

    /// <summary>Why the dialogs cannot be answered, or null.</summary>
    public static string? Problem => Instance.Value.Problem;

    /// <summary>Why Roslyn's own storage configuration is in use where Farol's should be, or null.</summary>
    public static string? StorageProblem => Instance.Value.StorageProblem;

    /// <summary>Runs an action whose dialog gets this answer. Outside this method, a dialog is answered as cancelled.</summary>
    public static async Task<T> AnsweringAsync<T>(Answer answer, Func<Task<T>> action)
    {
        if (Problem is { } problem)
        {
            throw Broken(problem);
        }

        Current.Value = answer;
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is MissingMemberException or TypeLoadException)
        {
            throw Broken(ex.Message);
        }
        finally
        {
            Current.Value = null;
        }
    }

    private static FarolException Broken(string problem) => new(
        ErrorCodes.Unexpected,
        $"This version of Roslyn does not offer what Farol needs for this refactoring: {problem}",
        "Make the change by hand, and report it as a Farol issue. The other tools are not affected.");

    /// <summary>Creates an internal type of Roslyn's by its only constructor with that many parameters.</summary>
    public static object New(Type type, params object?[] arguments)
    {
        var constructor = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).FirstOrDefault(c => c.GetParameters().Length == arguments.Length)
            ?? throw new MissingMethodException($"{type.Name} has no constructor of {arguments.Length} parameters.");
        try
        {
            return constructor.Invoke(arguments);
        }
        catch (ArgumentException ex)
        {
            throw new MissingMethodException($"{type.Name}'s constructor takes other parameters: {ex.Message}", ex);
        }
    }

    public static Type TypeOf(Type sibling, string name) =>
        sibling.Assembly.GetType(name) ?? throw new TypeLoadException($"{name} is not in {sibling.Assembly.GetName().Name}.");

    /// <summary>An <see cref="ImmutableArray{T}"/> of an internal type.</summary>
    public static object ArrayOf(Type element, IEnumerable<object> items)
    {
        var array = items.ToArray();
        var typed = Array.CreateInstance(element, array.Length);
        array.CopyTo(typed, 0);
        return typeof(ImmutableArray).GetMethods().Single(m => m.Name == nameof(ImmutableArray.CreateRange) && m.GetParameters().Length == 1 && m.GetGenericArguments().Length == 1)
            .MakeGenericMethod(element).Invoke(null, [typed])!;
    }

    private static (HostServices, string?, string?) Create()
    {
        try
        {
            var msbuild = typeof(MSBuildWorkspace).Assembly.GetType("Microsoft.CodeAnalysis.Host.Mef.MSBuildMefHostServices")
                ?? throw new TypeLoadException("MSBuildMefHostServices is gone.");
            var assemblies = (IEnumerable<Assembly>)(msbuild.GetProperty("DefaultAssemblies", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
                ?? throw new MissingMemberException("MSBuildMefHostServices.DefaultAssemblies is gone."));
            var features = Assembly.Load("Microsoft.CodeAnalysis.Features");
            var conventions = new ConventionBuilder();
            var parts = new List<Type>();
            var problem = AddParts(features, (typeof(ExtractInterfaceAnswers), ExtractInterfaceService), (typeof(PullUpAnswers), PullUpService), (typeof(ExtractClassAnswers), ExtractClassService));
            var storageProblem = OperatingSystem.IsWindows() ? null
                : typeof(Workspace).Assembly.GetType(DefaultStorageConfiguration)?.GetConstructor(Type.EmptyTypes) is null ? $"{DefaultStorageConfiguration} is gone."
                : AddParts(typeof(Workspace).Assembly, (typeof(OneSolutionStorage), StorageConfiguration));

            var container = new ContainerConfiguration()
                .WithAssemblies(assemblies.Append(features).Distinct())
                .WithParts(parts, conventions)
                .CreateContainer();
            return (MefHostServices.Create(container), problem, storageProblem);

            // Adds Farol's parts for these services, or none of them and says which service is gone.
            string? AddParts(Assembly assembly, params (Type Factory, string Service)[] group)
            {
                if (group.FirstOrDefault(p => assembly.GetType(p.Service) is null) is { Service: { } gone })
                {
                    return $"{gone} is gone.";
                }

                foreach (var (factory, service) in group)
                {
                    conventions.ForType(factory).Export<IWorkspaceServiceFactory>(e => e
                        .AddMetadata("ServiceType", assembly.GetType(service)!.AssemblyQualifiedName)
                        .AddMetadata("Layer", ServiceLayer.Host)
                        .AddMetadata("WorkspaceKinds", Array.Empty<string>()));
                    parts.Add(factory);
                }

                return null;
            }
        }
        catch (Exception ex) when (ex is MissingMemberException or TypeLoadException or CompositionFailedException or FileNotFoundException or InvalidCastException)
        {
            return (MSBuildWorkspaceServices(), ex.Message, ex.Message);
        }
    }

    private static HostServices MSBuildWorkspaceServices()
    {
        using var workspace = MSBuildWorkspace.Create();
        return workspace.Services.HostServices;
    }

    private static IWorkspaceService Proxy(string service) =>
        (IWorkspaceService)DispatchProxy.Create(Assembly.Load("Microsoft.CodeAnalysis.Features").GetType(service, throwOnError: true)!, typeof(DialogProxy));

    /// <summary>The part that answers extract interface's dialog.</summary>
    public sealed class ExtractInterfaceAnswers : IWorkspaceServiceFactory
    {
        public IWorkspaceService CreateService(HostWorkspaceServices workspaceServices) => Proxy(ExtractInterfaceService);
    }

    /// <summary>The part that answers pull members up's dialog.</summary>
    public sealed class PullUpAnswers : IWorkspaceServiceFactory
    {
        public IWorkspaceService CreateService(HostWorkspaceServices workspaceServices) => Proxy(PullUpService);
    }

    /// <summary>The part that answers extract base class's dialog.</summary>
    public sealed class ExtractClassAnswers : IWorkspaceServiceFactory
    {
        public IWorkspaceService CreateService(HostWorkspaceServices workspaceServices) => Proxy(ExtractClassService);
    }

    /// <summary>The part that gives a cache on disk to one solution of the process, where Roslyn keeps it by default.</summary>
    public sealed class OneSolutionStorage : IWorkspaceServiceFactory
    {
        public IWorkspaceService CreateService(HostWorkspaceServices workspaceServices)
        {
            var roslyn = typeof(Workspace).Assembly;
            var service = DispatchProxy.Create(roslyn.GetType(StorageConfiguration, throwOnError: true)!, typeof(OneSolutionStorageProxy));
            ((OneSolutionStorageProxy)service).Default = Activator.CreateInstance(roslyn.GetType(DefaultStorageConfiguration, throwOnError: true)!);
            return (IWorkspaceService)service;
        }
    }

    /// <summary>Roslyn's default configuration, except that only one solution of the process has a location.</summary>
    public class OneSolutionStorageProxy : DispatchProxy
    {
        private static readonly FirstClaim OfProcess = new();

        internal object? Default { get; set; }

        /// <summary>The process's claim; a test gives its own.</summary>
        internal FirstClaim Claim { get; set; } = OfProcess;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var answer = targetMethod!.Invoke(Default, args);
            return answer is string && args is [{ } key] && !Claim.Take(key.GetType().GetProperty("FilePath")?.GetValue(key) as string) ? null : answer;
        }
    }

    /// <summary>The first path that asks holds the claim for as long as the process lives.</summary>
    internal sealed class FirstClaim
    {
        private string? _holder;

        public bool Take(string? path) => path is not null && (Interlocked.CompareExchange(ref _holder, path, null) ?? path) == path;
    }

    /// <summary>Answers any of the three services, each of which has one method that returns the options picked.</summary>
    public class DialogProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var type = targetMethod!.ReturnType;
            var isTask = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>);
            var options = isTask ? type.GetGenericArguments()[0] : type;
            var answer = Current.Value is { } answering
                ? answering(options, args ?? [])
                : options.GetField("Cancelled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
            return isTask ? typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(options).Invoke(null, [answer]) : answer;
        }
    }
}
