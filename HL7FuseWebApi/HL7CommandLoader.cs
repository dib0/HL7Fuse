using NHapi.Base.Model;
using SuperSocket.SocketBase.Command;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;

namespace HL7FuseWebApi
{
    public static class HL7CommandLoader
    {
        // Cache thread-safe dei comandi già caricati (Chiave: prefissoVersione es. "V25.", Valore: istanza ICommand)
        private static readonly ConcurrentDictionary<string, ICommand> _commandCache = new(StringComparer.OrdinalIgnoreCase);

        // Mantiene un riferimento al LoadContext per evitare che venga scaricato mentre i comandi sono in cache
        private static PluginLoadContext? _sharedLoadContext;
        private static readonly object _loadLock = new();

        public static TCommand? CaricaComandoPerVersione<TCommand>(
            ILogger logger, IConfiguration configuration, IWebHostEnvironment environment, IMessage message, out string strConfigExist)
            where TCommand : class, ICommand
        {
            string strConfig = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, $"{environment.ApplicationName}.dll.config");
            strConfigExist = File.Exists(strConfig)
                ? $"Config exists: {strConfig}"
                : $"Config does not exists: {strConfig}";

            if (message == null)
                throw new ArgumentNullException(nameof(message));

            // 1. Estrae MSH-12 tramite NHapi (es. "2.5" -> "V25.")
            string versioneRaw = message.Version;
            if (string.IsNullOrWhiteSpace(versioneRaw))
                throw new InvalidOperationException("Versione HL7 (MSH-12) non presente nel messaggio.");

            string prefissoVersione = $"V{versioneRaw.Replace(".", "").Trim()}.";

            // 2. Controlla se il comando è già presente in cache (nessun accesso al disco o Reflection)
            if (_commandCache.TryGetValue(prefissoVersione, out ICommand? cachedCommand) && cachedCommand is TCommand typedCommand)
            {
                logger.LogDebug("Comando recuperato dalla cache per versione: {PrefissoVersione}", prefissoVersione);
                return typedCommand;
            }

            // 3. Se non è in cache, carica l'assembly e cerca il comando (con lock per evitare caricamenti simultanei)
            lock (_loadLock)
            {
                // Doppio controllo dopo aver acquisito il lock
                if (_commandCache.TryGetValue(prefissoVersione, out cachedCommand) && cachedCommand is TCommand doubleCheckedCommand)
                {
                    return doubleCheckedCommand;
                }

                logger.LogWarning(strConfigExist);

                string? assemblyName = configuration["commandAssemblies:assembly"];
                if (string.IsNullOrWhiteSpace(assemblyName))
                    throw new MissingFieldException("Configurazione 'commandAssemblies:assembly' mancante.", nameof(configuration));

                string? folderPlugIn = configuration["commandAssemblies:folder"];
                if (string.IsNullOrEmpty(folderPlugIn))
                    folderPlugIn = "plugins";

                string percorsoDll = Path.IsPathFullyQualified(folderPlugIn)
                    ? Path.Combine(folderPlugIn, $"{assemblyName}.dll")
                    : Path.Combine(environment.ContentRootPath, folderPlugIn, $"{assemblyName}.dll");

                if (!File.Exists(percorsoDll))
                    throw new MissingFieldException($"File DLL {percorsoDll} non trovato al percorso specificato.");

                Type tipoInterfaccia = typeof(TCommand);

                // Inizializza il PluginLoadContext una sola volta
                _sharedLoadContext ??= new PluginLoadContext(logger, percorsoDll, typeof(TCommand));
                Assembly assembly = _sharedLoadContext.LoadFromAssemblyPath(percorsoDll);

                foreach (Type tipo in assembly.GetExportedTypes())
                {
                    if (tipo.IsInterface || tipo.IsAbstract || !tipoInterfaccia.IsAssignableFrom(tipo))
                        continue;

                    if (Activator.CreateInstance(tipo) is TCommand istanzaComando)
                    {
                        if (!string.IsNullOrEmpty(istanzaComando.Name) &&
                            istanzaComando.Name.StartsWith(prefissoVersione, StringComparison.OrdinalIgnoreCase))
                        {
                            // Salva l'istanza nella ConcurrentDictionary per le chiamate future
                            _commandCache.TryAdd(prefissoVersione, istanzaComando);
                            logger.LogInformation("Comando {Comando} caricato e salvato in cache per {PrefissoVersione}", tipo.FullName, prefissoVersione);
                            return istanzaComando;
                        }
                    }
                }
            }

            return null;
        }
    }
}