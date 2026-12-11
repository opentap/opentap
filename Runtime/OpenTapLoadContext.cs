using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace OpenTap.Hosting;

// One shared dependency universe for the CLI, engine and plugins. This is not
// plugin isolation. Unloading is cooperative and requested by the lifetime handle.
sealed class OpenTapLoadContext : AssemblyLoadContext
{
    readonly string appDirectory;
    readonly Dictionary<string, string> platformAssemblies;
    Func<string, Assembly> resolver;

    public OpenTapLoadContext(string appDirectory) : base("OpenTAP", isCollectible: true)
    {
        this.appDirectory = appDirectory;
        platformAssemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            // Only use framework entries as additional candidates. Application dependencies
            // are selected from the installation by the OpenTAP resolver.
            .Where(path => string.Equals(Path.GetDirectoryName(path),
                Path.GetDirectoryName(typeof(object).Assembly.Location), StringComparison.OrdinalIgnoreCase))
            .GroupBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    Assembly LoadFile(string path)
    {
        path = Path.GetFullPath(path);
        var name = Path.GetFileNameWithoutExtension(path);
        // A selected runtime file must use the runtime's Default copy. Loading
        // framework infrastructure privately can start permanent background threads
        // (e.g. SocketAsyncEngine) that keep the entire context alive.
        // This does not override selection: newer local package candidates still
        // load privately, even when they have the same name as a runtime assembly.
        if (platformAssemblies.TryGetValue(name, out var platformPath) &&
            string.Equals(path, Path.GetFullPath(platformPath), StringComparison.Ordinal))
            return Default.LoadFromAssemblyPath(path);
        return LoadFromAssemblyPath(path);
    }

    static bool SameIdentity(AssemblyName a, AssemblyName b) =>
        string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase) &&
        (a.CultureName == null || string.Equals(a.CultureName, b.CultureName ?? "", StringComparison.OrdinalIgnoreCase)) &&
        // A partial identity may omit the token. Only constrain signing identity
        // when the request supplies one (including an explicit PublicKeyToken=null).
        (a.GetPublicKeyToken() == null ||
         a.GetPublicKeyToken().SequenceEqual(b.GetPublicKeyToken() ?? Array.Empty<byte>()));

    // Resolve partial identities before passing a full identity to the CLR. The CLR
    // may normalize an omitted token to PublicKeyToken=null during name-based loading.
    internal Assembly LoadPreloadedAssembly(AssemblyName name)
    {
        var candidates = Directory.EnumerateFiles(appDirectory, name.Name + ".dll", SearchOption.AllDirectories)
            .Concat(platformAssemblies.TryGetValue(name.Name, out var platformPath) ? new[] { platformPath } : Array.Empty<string>())
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Contains("obj"))
            .Select(path => (Path: path, Name: ReadIdentity(path)))
            .Where(candidate => SameIdentity(name, candidate.Name) &&
                (name.Version == null || name.Version == candidate.Name.Version))
            .OrderByDescending(candidate => candidate.Name.Version)
            .ThenBy(candidate => candidate.Path, StringComparer.Ordinal);
        foreach (var candidate in candidates)
            return LoadFile(candidate.Path);
        throw new FileNotFoundException($"No assembly matching preload '{name}' was found in the installation.");
    }

    public Assembly LoadSelectedFile(string path) => LoadFromAssemblyName(AssemblyName.GetAssemblyName(path));

    bool IsVisible(Assembly assembly) => GetLoadContext(assembly) == this;

    string[] AdditionalCandidates(string name) => platformAssemblies.TryGetValue(name, out var path)
        ? new[] { path } : Array.Empty<string>();

    Type ResolveType(Assembly assembly, string name)
    {
        using (EnterContextualReflection())
            return assembly.GetType(name, throwOnError: true);
    }

    // Once unload starts the runtime temporarily roots the context itself. Do
    // not let that context retain a delegate into its collectible engine graph.
    public void ReleaseEngine() => resolver = null;

    public void ConfigureEngine(Assembly engine)
    {
        var bridge = engine.GetType("OpenTap.AssemblyLoading", throwOnError: true);
        var configure = bridge.GetMethod("Configure", BindingFlags.Static | BindingFlags.NonPublic);
        resolver = (Func<string, Assembly>)configure.Invoke(null, new object[]
        {
            (Func<string, Assembly>)LoadFile,
            (Func<string, Assembly>)LoadSelectedFile,
            (Func<Assembly, bool>)IsVisible,
            (Func<string, string[]>)AdditionalCandidates,
            (Func<Assembly, string, Type>)ResolveType
        });
    }

    static AssemblyName ReadIdentity(string path)
    {
        // Metadata inspection may initialize framework helpers through Type.GetType.
        // Do not recursively resolve those helpers in the context being bootstrapped.
        using (Default.EnterContextualReflection())
            return AssemblyName.GetAssemblyName(path);
    }

    protected override Assembly Load(AssemblyName name)
    {
        // Use the runtime's netstandard facade rather than bundled compatibility
        // facades, which can create forwarding cycles in a private context.
        // Default binding validates the requested identity without metadata reads.
        if (string.Equals(name.Name, "netstandard", StringComparison.OrdinalIgnoreCase))
            return Default.LoadFromAssemblyName(name);

        if (resolver != null)
            return resolver(name.FullName); // null intentionally falls back to Default.

        // Only needed while configuring the engine, before its resolver is ready.
        // Keep bootstrap infrastructure BCL-only, and search Dependencies as well.
        var candidates = Directory.EnumerateFiles(appDirectory, name.Name + ".dll", SearchOption.AllDirectories)
            .Concat(platformAssemblies.TryGetValue(name.Name, out var platformPath) ? new[] { platformPath } : Array.Empty<string>())
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Contains("obj"))
            .Select(path => (Path: path, Name: ReadIdentity(path)))
            .Where(candidate => SameIdentity(name, candidate.Name) &&
                (name.Version == null || candidate.Name.Version >= name.Version))
            .OrderByDescending(candidate => candidate.Name.Version)
            .ThenBy(candidate => candidate.Path, StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            try { return LoadFile(candidate.Path); }
            catch (Exception ex) when (ex is BadImageFormatException || ex is FileLoadException || ex is FileNotFoundException)
            {
                Console.Error.WriteLine($"Unable to load bootstrap candidate {candidate.Path}: {ex.Message}");
            }
        }
        return null;
    }
}
