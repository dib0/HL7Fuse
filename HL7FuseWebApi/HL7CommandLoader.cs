using System;
using System.Collections.Generic;
using System.Reflection;
using NHapi.Base.Model;
using SuperSocket.SocketBase.Command;

namespace HL7FuseWebApi
{
    public static class HL7CommandLoader
    {
        /// <summary>
        /// Cerca nell'assembly specificato la classe che implementa TCommand (ICommand di SuperSocket)
        /// la cui proprietà Name inizia con la versione MSH-12 del messaggio HL7 (es. "V25."),
        /// accettando qualsiasi suffisso successivo.
        /// </summary>
        /// <typeparam name="TCommand">Il tipo di comando SuperSocket (es. ICommand&lt;MLLPSession, HL7RequestInfo&gt;)</typeparam>
        /// <param name="message">Il messaggio HL7 parsato da NHapi</param>
        /// <param name="nomeAssembly">Il nome della singola DLL (senza .dll) in cui cercare il comando</param>
        /// <returns>L'istanza del comando SuperSocket corrispondente, oppure null se non trovato</returns>
        public static TCommand CaricaComandoPerVersione<TCommand>(
            ILogger logger, IConfiguration configuration, IWebHostEnvironment environment, IMessage message, out String strConfigExist)
            where TCommand : class, ICommand
        {
            String strConfig = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, $"{environment.ApplicationName}.dll.config");
            strConfigExist = String.Empty;
            if (!System.IO.File.Exists(strConfig))
                strConfigExist = $"Config does not exists: {strConfig}";
            else
                strConfigExist = $"Config exists: {strConfig}";
            logger.LogWarning(strConfigExist);
            // 1. Legge il nome dell'assembly da appsettings.json
            string? assemblyName = configuration["commandAssemblies:assembly"];
            logger.LogDebug($"commandAssemblies: {assemblyName}");
            if (string.IsNullOrWhiteSpace(assemblyName))
                throw new MissingFieldException("Configurazione 'commandAssemblies:assembly' mancante.", nameof(configuration));
            if (message == null)
                throw new ArgumentNullException(nameof(message));
            string? folderPlugIn = configuration["commandAssemblies:folder"];
            String percorsoDll;
            if (String.IsNullOrEmpty(folderPlugIn))
                folderPlugIn="plugins";
            if (Path.IsPathFullyQualified(folderPlugIn))
                percorsoDll = Path.Combine(folderPlugIn, $"{assemblyName}.dll");
            else
                percorsoDll = Path.Combine(environment.ContentRootPath, @"plugins", $"{assemblyName}.dll");
            logger.LogDebug($"percorsoDll: {percorsoDll}");

            if (!System.IO.File.Exists(percorsoDll))
                throw new MissingFieldException($"File DLL {percorsoDll} non trovato al percorso specificato.");
            logger.LogDebug($"dll trovata: {percorsoDll}");

            // 1. Estrae MSH-12 tramite NHapi (es. "2.5" -> "V25.")
            string versioneRaw = message.Version;
            logger.LogDebug($"message version: {versioneRaw}");
            if (string.IsNullOrWhiteSpace(versioneRaw))
                throw new InvalidOperationException("Versione HL7 (MSH-12) non presente nel messaggio.");

            // Aggiungo il punto finale per evitare falsi positivi (es. evitare che "V2" combaci con "V25.Qualcosa")
            string prefissoVersione = $"V{versioneRaw.Replace(".", "").Trim()}.";
            logger.LogDebug($"prefissoVersione: {prefissoVersione}");
            Type tipoInterfaccia = typeof(TCommand);

            // Carica il singolo assembly
            var loadContext = new PluginLoadContext(logger, percorsoDll, typeof(TCommand));
            Assembly assembly = loadContext.LoadFromAssemblyPath(percorsoDll);
            logger.LogDebug($"assembly: {(assembly!=null?assembly.FullName:"(nesun assembly)")}");
            foreach (Type tipo in assembly.GetExportedTypes())
            {
                // Scarta interfacce, classi astratte e classi che non implementano TCommand
                if (tipo.IsInterface || tipo.IsAbstract || !tipoInterfaccia.IsAssignableFrom(tipo))
                    continue;

                // Istanzia la classe per leggerne la proprietà Name di ICommand
                if (Activator.CreateInstance(tipo) is TCommand istanzaComando)
                {
                    // Verifica se Name inizia con "V25." indipendentemente da ciò che segue
                    logger.LogDebug($"assembly: {assembly}, tipo {tipo.ToString()}");
                    if (!string.IsNullOrEmpty(istanzaComando.Name) &&
                        istanzaComando.Name.StartsWith(prefissoVersione, StringComparison.OrdinalIgnoreCase))
                    {
                        logger.LogDebug($"istanzaComando: {istanzaComando.ToString()}");
                        return istanzaComando; // Restituisce la prima classe corrispondente trovata
                    }
                }
            }
            return null; // Nessun comando trovato per quella versione
        }
    }
}
