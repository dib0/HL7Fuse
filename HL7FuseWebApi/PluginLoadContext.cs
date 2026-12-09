using SuperSocket.SocketEngine.Configuration;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;

namespace HL7FuseWebApi
{
    public class PluginLoadContext : AssemblyLoadContext
    {
        private readonly ILogger _logger;
        private readonly AssemblyDependencyResolver _resolver;
        private readonly HashSet<string> _sharedAssemblies;
        private static System.String _strPathMicrosoftAspNetCoreApp = GetNetPath("AspNetCore");
        private static System.String _strPathMicrosoftNetCoreApp = GetNetPath("NetCore");
        private static System.String _strPathMicrosoftWindowsDesktopApp = GetNetPath("WindowsDesktop");
        private static System.String GetNetPath(System.String strKeyword)
        {
            System.String strPath = @$"{System.IO.Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName)}\Shared\Microsoft.{strKeyword}.App\{Environment.Version.ToString()}";
            if (!System.IO.Directory.Exists(strPath))
                strPath = @$"{Environment.ExpandEnvironmentVariables("%ProgramW6432%")}\DotNet\Shared\Microsoft.{strKeyword}.App\{Environment.Version.ToString()}";
            if (!System.IO.Directory.Exists(strPath))
                strPath = null;
            return strPath;
        }

        public PluginLoadContext(ILogger logger,string pluginPath, Type contractType) : base(isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(pluginPath);
            _sharedAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _logger = logger;
            // Registra automaticamente l'assembly dell'interfaccia (SuperSocket.SocketBase)
            // e gli assembly dei suoi parametri generici (MLLPSession, HL7RequestInfo, NHapi.Base, ecc.)
            RegistraAssemblyCondivisi(contractType);
        }

        private void RegistraAssemblyCondivisi(Type type)
        {
            string? name = type.Assembly.GetName().Name;
            if (!string.IsNullOrEmpty(name))
            {
                _sharedAssemblies.Add(name);
            }

            // Scansiona i parametri generici (MLLPSession e HL7RequestInfo)
            if (type.IsGenericType)
            {
                foreach (Type arg in type.GetGenericArguments())
                {
                    RegistraAssemblyCondivisi(arg);
                }
            }
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Forza l'uso degli assembly già caricati dall'applicazione principale
            if (assemblyName.Name != null && (
                assemblyName.Name.StartsWith("HL7Fuse") ||
                assemblyName.Name.StartsWith("NHapi") ||
                assemblyName.Name.StartsWith("SuperSocket")))
            {
                return null; // Delega a AssemblyLoadContext.Default
            }

            string? assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
            if (assemblyPath != null)
            {
                return LoadFromAssemblyPath(assemblyPath);
            }

            return AssemblyResolve(assemblyName);
        }
        private Assembly? AssemblyResolve(AssemblyName asm) 
        {
            Assembly assembly = null;
            var dirs = Directory.GetDirectories(AppDomain.CurrentDomain.BaseDirectory).Concat(Directory.GetDirectories(Directory.GetCurrentDirectory())).ToList();
            dirs.Insert(0, Directory.GetCurrentDirectory());
            dirs.Insert(0, AppDomain.CurrentDomain.BaseDirectory);
            if (!System.String.IsNullOrEmpty(_strPathMicrosoftAspNetCoreApp))
                dirs.Insert(0, _strPathMicrosoftAspNetCoreApp);
            if (!System.String.IsNullOrEmpty(_strPathMicrosoftNetCoreApp))
                dirs.Insert(0, _strPathMicrosoftNetCoreApp);
            if (!System.String.IsNullOrEmpty(_strPathMicrosoftWindowsDesktopApp))
                dirs.Insert(0, _strPathMicrosoftWindowsDesktopApp);
            AssemblyName assCurrent = new AssemblyName(asm.Name);
            _logger.LogTrace($"HL7FuseWebApi.AssemblyResolve -> Assembly to Load {assCurrent.Name}");
            foreach (var p in dirs.Select(i => Path.Combine(i, new AssemblyName(asm.Name).Name + ".dll")).Where(i => File.Exists(i)))
                try
                {
                    assembly = Assembly.LoadFrom(p);
                    _logger.LogTrace($"HL7FuseWebApi.AssemblyResolve-> Assembly {assCurrent.Name} Loaded");
                    break;
                }
                catch (Exception ex) { _logger.LogError(ex.Message, ex); }
            if (assembly == null)
            {
                if (assCurrent.Name.ToLower().EndsWith(".resources"))
                    _logger.LogTrace($"HL7FuseWebApi.AssemblyResolve -> Assembly {assCurrent.Name} Not Found!");
                else
                    _logger.LogTrace($"HL7FuseWebApi.AssemblyResolve -> Assembly {assCurrent.Name} Not Found!");
            }
            return assembly;
        }
    }
}