using System;
using System.Reflection;

namespace OpenTap
{
    // Hosts may configure these callbacks before initializing PluginManager. Without
    // explicit bootstrap, every runtime uses the legacy Assembly.LoadFrom behavior.
    // All signatures deliberately use .NET Standard types.
    internal static class AssemblyLoading
    {
        internal static bool IsHosted;
        internal static Func<string, Assembly> LoadFromPath = Assembly.LoadFrom;
        internal static Func<string, Assembly> LoadSelectedPath = Assembly.LoadFrom;
        internal static Func<string, string[]> AdditionalCandidates = name => new string[0];
        internal static Func<Assembly, bool> IsVisible = CreateVisibilityFilter();

        static Func<Assembly, bool> CreateVisibilityFilter()
        {
            // Keep the engine .NET Standard-compatible. On ALC-capable runtimes,
            // scope process-wide discovery to the context owning this engine, not
            // to collectibility: foreign non-collectible assemblies are foreign too.
            var contextType = typeof(object).Assembly.GetType("System.Runtime.Loader.AssemblyLoadContext")
                ?? Type.GetType("System.Runtime.Loader.AssemblyLoadContext, System.Runtime.Loader", false);
            if (contextType == null)
                return assembly => true; // .NET Framework retains AppDomain-wide discovery.

            var getContext = (Func<Assembly, object>)contextType.GetMethod("GetLoadContext",
                BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Assembly) }, null)
                .CreateDelegate(typeof(Func<Assembly, object>));
            var owner = getContext(typeof(AssemblyLoading).Assembly);
            return assembly => ReferenceEquals(getContext(assembly), owner);
        }
        internal static Func<Assembly, string, Type> ResolveType = (assembly, name) => assembly.GetType(name, true);

        internal static Func<string, Assembly> Configure(Func<string, Assembly> loadFromPath,
            Func<string, Assembly> loadSelectedPath, Func<Assembly, bool> isVisible,
            Func<string, string[]> additionalCandidates, Func<Assembly, string, Type> resolveType)
        {
            IsHosted = true;
            LoadFromPath = loadFromPath;
            LoadSelectedPath = loadSelectedPath;
            IsVisible = isVisible;
            AdditionalCandidates = additionalCandidates;
            ResolveType = resolveType;
            PluginManager.Initialize();
            return PluginManager.ResolveAssembly;
        }
    }
}
