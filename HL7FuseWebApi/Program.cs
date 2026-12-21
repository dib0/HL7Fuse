using HL7FuseWebApi;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using System.Text;

// Abilita la verifica delle firme XML SAML2 firmate con rsa-sha1 (usato da STS legacy / WSO2)
AppContext.SetSwitch("Switch.System.Security.Cryptography.Xml.UseInsecureHashAlgorithms", true);

// Configurazione di Serilog con Serilog.Sinks.RollingFile
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .WriteTo.File(
        path: "logs/log-.txt",               // Cartella "logs" nella root dell'app
        rollingInterval: RollingInterval.Day, // Crea un nuovo file ogni giorno (es. log-20261121.txt)
        retainedFileCountLimit: 30,           // Mantiene gli ultimi 30 giorni di log
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}"
    )
    .CreateLogger();
try
{
    var builder = WebApplication.CreateBuilder(args);
    // Aumenta il limite dimensione header (utile per asserzioni SAML2 grandi nell'header Authorization)
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.Limits.MaxRequestHeadersTotalSize = 262144; // 64 KB
    });
    // Collega Serilog all'host ASP.NET Core
    builder.Host.UseSerilog();

    // 1. Aggiunge i controller e abilita la lettura di stringhe raw (text/plain e application/hl7-v2) nel Body
    builder.Services.AddControllers(options =>
    {
        options.InputFormatters.Insert(0, new RawStringInputFormatter());
    });

    // --- COMMUTAZIONE AUTENTICAZIONE (Jwt vs Saml2) ---
    string authMode = builder.Configuration["AuthMode"] ?? "Jwt";

    if (authMode.Equals("Saml2", StringComparison.OrdinalIgnoreCase))
    {
        builder.Services.AddAuthentication("Saml2")
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, Saml2AuthenticationHandler>("Saml2", null);
    }
    else
    {
        var jwtSettings = builder.Configuration.GetSection("Jwt");
        var key = Encoding.UTF8.GetBytes(jwtSettings["Client_Secret"]!);

        builder.Services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = jwtSettings.GetValue<bool>("ValidateIssuer"),
                ValidateAudience = jwtSettings.GetValue<bool>("ValidateAudience"),
                ValidateLifetime = jwtSettings.GetValue<bool>("ValidateLifetime"),
                ValidateIssuerSigningKey = jwtSettings.GetValue<bool>("ValidateIssuerSigningKey"),
                ValidIssuer = jwtSettings["Issuer"],
                ValidAudience = jwtSettings["Audience"],
                IssuerSigningKey = new SymmetricSecurityKey(key)
            };
        });
    }

    builder.Services.AddAuthorization();

    // Add services to the container.

    //builder.Services.AddControllers();
    // Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
    builder.Services.AddOpenApi();
    builder.Services.AddMemoryCache();

    var app = builder.Build();

    // Registra le richieste HTTP in ingresso
    app.UseSerilogRequestLogging();

    // Configure the HTTP request pipeline.
    if (app.Environment.IsDevelopment())
    {
        app.MapOpenApi();
    }

    app.UseHttpsRedirection();

    // 3. L'ordine è fondamentale: prima Authentication, poi Authorization
    app.UseAuthentication();
    app.UseAuthorization();

    app.MapControllers();

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "L'applicazione si è arrestata in modo imprevisto");
}
finally
{
    Log.CloseAndFlush();
}