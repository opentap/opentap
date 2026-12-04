using System;
using System.IO;
using System.Reflection;
using System.Collections.Generic;

namespace OpenTap.Hosting;

/// <summary>Builds initialized, disposable private OpenTAP contexts.</summary>
public static class ApplicationHost
{
    public sealed class Builder
    {
        readonly List<(string Path, AssemblyName Identity)> preloads = new();

        /// <summary>Preloads an assembly identity before initializing the engine.
        /// A specified version must match exactly. Requests are applied in insertion order.</summary>
        public Builder WithPreloadedAssembly(AssemblyName identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentException.ThrowIfNullOrWhiteSpace(identity.Name);
            preloads.Add((null, (AssemblyName)identity.Clone())); // Preserve omitted identity fields.
            return this;
        }

        /// <summary>Preloads an assembly by display name, optionally including a version and public key token.</summary>
        public Builder WithPreloadedAssembly(string assemblyIdentity)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(assemblyIdentity);
            return WithPreloadedAssembly(new AssemblyName(assemblyIdentity));
        }

        /// <summary>Preloads the exact file into the private context before engine initialization.
        /// Relative paths are resolved when this method is called.</summary>
        public Builder WithPreloadedAssemblyPath(string assemblyPath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);
            preloads.Add((System.IO.Path.GetFullPath(assemblyPath), null));
            return this;
        }
        /// <summary>Initializes the private engine and resolver without invoking application code.</summary>
        public ApplicationHostContext Build()
        {
            var enginePath = typeof(TestPlan).Assembly.Location;
            if (!File.Exists(enginePath)) throw new FileNotFoundException("The installation does not contain OpenTap.dll.", enginePath);
            var context = new OpenTapLoadContext(Path.GetDirectoryName(enginePath));
            var host = new ApplicationHostContext(context);
            try
            {
                using (context.EnterContextualReflection())
                {
                    foreach (var preload in preloads)
                    {
                        if (preload.Path != null)
                        {
                            var loaded = context.LoadFromAssemblyPath(preload.Path);
                            if (!string.Equals(loaded.Location, preload.Path,
                                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                                throw new FileLoadException($"The context already contains a different file for preload '{preload.Path}'.");
                        }
                        else
                        {
                            var requested = preload.Identity;
                            var loaded = context.LoadPreloadedAssembly(requested);
                            var actual = loaded.GetName();
                            if (requested.Version != null && requested.Version != actual.Version)
                                throw new FileLoadException($"Preload '{requested}' resolved to '{actual}' instead of the requested version.");
                        }
                    }
                }
                var engine = context.LoadFromAssemblyPath(Path.GetFullPath(enginePath));
                host.SetShutdown(engine.GetType("OpenTap.ApplicationContext", true)
                    .GetMethod("DisposeInstance", BindingFlags.NonPublic | BindingFlags.Static).CreateDelegate<Action>());
                using (context.EnterContextualReflection()) context.ConfigureEngine(engine);
                return host;
            }
            catch
            {
                host.Dispose();
                throw;
            }
        }
    }
}
