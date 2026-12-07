using System.Reflection;
using System.Runtime.Loader;

namespace HL7FuseWebApi
{
    public class PluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;
        private readonly HashSet<string> _sharedAssemblies;

        public PluginLoadContext(string pluginPath, Type contractType) : base(isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(pluginPath);
            _sharedAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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
            // Forza il caricamento dal contesto Default della Web API per tutti i tipi del contratto
            if (assemblyName.Name != null && _sharedAssemblies.Contains(assemblyName.Name))
            {
                return null;
            }

            string? assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
            if (assemblyPath != null)
            {
                return LoadFromAssemblyPath(assemblyPath);
            }

            return null;
        }
    }
}