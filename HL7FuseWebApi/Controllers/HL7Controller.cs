using HL7Fuse.Services;
using HL7Fuse.Services.Protocol;
using HL7FuseWebApi.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.Tokens.Saml2;
using NHapi.Base.Model;
using NHapi.Base.Parser;
using SuperSocket.SocketBase.Command;
using System.IdentityModel.Tokens.Jwt;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml;

namespace HL7FuseWebApi.Controllers;

//[Authorize(AuthenticationSchemes = "Bearer")]
[Authorize]
[ApiController]
[Route("api/[controller]")]
public class HL7Controller : ControllerBase
{
    private readonly ILogger<HL7Controller> _logger;
    private readonly IConfiguration _configuration;
    private readonly IServiceProvider _serviceProvider;
    private readonly IWebHostEnvironment _environment;
    private readonly IMemoryCache _cache;
    public HL7Controller(IConfiguration configuration, IServiceProvider serviceProvider, ILogger<HL7Controller> logger, IWebHostEnvironment webHostEnvironment, IMemoryCache cache)
    {
        _configuration = configuration;
        _serviceProvider = serviceProvider;
        _logger = logger;
        _environment = webHostEnvironment;
        _cache = cache;
    }
    [Produces("application/json")]
    [AllowAnonymous]
    [HttpGet("test")]
    public async Task<IActionResult> Test()
    {
        ICommand<MLLPSession, HL7RequestInfo> commandInstance;
        String strConfigExist = String.Empty;
        try
        {
            PipeParser parser = new PipeParser();
            IMessage hl7ToProcessMessage = parser.Parse("MSH|^~\\&|SISTEMA_RICEVENTE|STRUTTURA_RIC|SISTEMA_MITTENTE|STRUTTURA_MITT|20261207194100||ACK|MSG00001|P|2.5\r\nMSA|AA|MSG_ORIGINALE_123|Messaggio elaborato con successo");
            // 1. Carico l'assembly nel contesto predefinito
            commandInstance = HL7CommandLoader.CaricaComandoPerVersione<ICommand<MLLPSession, HL7RequestInfo>>(_logger, _configuration, _environment, hl7ToProcessMessage, out strConfigExist);

            if (commandInstance == null)
                return StatusCode(500, $"Nessuna classe trovata in gradi di getire il mesasggio.");

            HL7Fuse.Services.Protocol.HL7RequestInfo hL7RequestInfo = new HL7Fuse.Services.Protocol.HL7RequestInfo()
            {
                ErrorMessage = null,
                Key = Guid.NewGuid().ToString(),
                Message = hl7ToProcessMessage
            };
            commandInstance.ExecuteCommand(null, hL7RequestInfo);

            if (hL7RequestInfo.WasUnknownRequest)
                return BadRequest("Was Unknown HL7 Request");
            if (!String.IsNullOrEmpty(hL7RequestInfo.ErrorMessage))
                return BadRequest($"Errore grave: {hL7RequestInfo.ErrorMessage}");
            if (hL7RequestInfo?.ResponseMessage==null)
                return BadRequest($"Errore grave, ResponseMessage is null");
            return Ok(parser.Encode(hL7RequestInfo.ResponseMessage));
        }
        catch (Exception ex)
        {
            return StatusCode(500, $"Error  {ex.GetHL7FuseInnerMostException().Message} in test get method.");
        }   

        return Ok(new
        {
            ConfigExist = strConfigExist,
            targetType = $"targetType={commandInstance.Name}",
            message = "Test completato con successo."
        });
    }

    [Produces("application/json")]
    [AllowAnonymous]
    [HttpPost("login")]
    public async Task<IActionResult> Login([FromForm] Login login)
    {
        await Task.CompletedTask;


        string authMode = _configuration["AuthMode"] ?? "Jwt";
        if (!authMode.Equals("Jwt", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { message = "Endpoint /login non necessario in modalità SAML2: inviare l'asserzione nell'header Authorization di /api/hl7/send." });
        }
        string subjectId;

        // --- FLUSSO CLASSICO JWT CLIENT CREDENTIALS ---
        if (string.IsNullOrEmpty(login.Client_Id) || string.IsNullOrEmpty(login.Client_Secret))
            return Unauthorized(new { message = "Credenziali vuote." });

        if (login.Client_Id != _configuration["Jwt:Client_Id"] ||
            login.Client_Secret != _configuration["Jwt:Client_Secret"] ||
            login.Scope != _configuration["Jwt:Scope"] ||
            login.Grant_Type != _configuration["Jwt:Grant_Type"])
        {
            return Unauthorized(new { message = "Credenziali non valide." });
        }

        subjectId = login.Client_Id;

        // --- GENERAZIONE DEL TOKEN JWT (Comune a entrambe le modalità) ---
        var jwtSettings = _configuration.GetSection("Jwt");
        var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings["Client_Secret"]!));
        var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);

        var claims = new[]
        {
        new Claim(JwtRegisteredClaimNames.Sub, subjectId),
        new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
        new Claim(ClaimTypes.Name, subjectId),
        new Claim("auth_mode", authMode)
    };

        var expireTimeSecs = Convert.ToInt32(jwtSettings["Expire_Time"]);
        var token = new JwtSecurityToken(
            issuer: jwtSettings["Issuer"],
            audience: jwtSettings["Audience"],
            claims: claims,
            expires: DateTime.UtcNow.AddSeconds(expireTimeSecs),
            signingCredentials: credentials
        );

        var tokenHandler = new JwtSecurityTokenHandler { SetDefaultTimesOnTokenCreation = false };
        var tokenString = tokenHandler.WriteToken(token);

        return Ok(new
        {
            access_token = tokenString,
            token_type = "Bearer",
            expires_in = expireTimeSecs
        });
    }

    [Authorize]
    [HttpPost("send")]
    [Produces("text/plain")]
    public async Task<IActionResult> Send([FromBody] String HL7Message)
    {
        _logger.LogInformation("Ricevuto messaggio HL7 di {Length} caratteri", HL7Message.Length);

        if (string.IsNullOrWhiteSpace(HL7Message))
            return BadRequest(new { message = "Il messaggio HL7 non può essere vuoto." });

        PipeParser parser = new PipeParser();
        IMessage hl7ToProcessMessage = parser.Parse(HL7Message);
        String strConfigExist = String.Empty;

        try
        {
            // 1. Carico l'assembly nel contesto predefinito
            ICommand<MLLPSession, HL7RequestInfo> commandInstance = HL7CommandLoader.CaricaComandoPerVersione<ICommand<MLLPSession, HL7RequestInfo>>(_logger, _configuration, _environment, hl7ToProcessMessage, out strConfigExist);

            if (commandInstance == null)
                return StatusCode(500, $"Nessuna classe trovata in gradi di getire il mesasggio.");

            HL7RequestInfo hL7RequestInfo = new HL7RequestInfo()
            {
                 ErrorMessage = null,
                 Key = Guid.NewGuid().ToString(),
                 Message = hl7ToProcessMessage
            };
            commandInstance.ExecuteCommand(null, hL7RequestInfo);
            //serve a scopo d itest
            //hL7RequestInfo.ResponseMessage = hl7ToProcessMessage;

            if (hL7RequestInfo.WasUnknownRequest)
                return BadRequest("Was Unknown HL7 Request");
            if (!String.IsNullOrEmpty(hL7RequestInfo.ErrorMessage))
                return BadRequest($"Errore grave: {hL7RequestInfo.ErrorMessage}");
            if (hL7RequestInfo?.ResponseMessage == null)
                return BadRequest($"Errore grave, ResponseMessage is null");
            // Qui inserirai la tua logica di parsing o inoltro del messaggio HL7
            await Task.CompletedTask;
            //return Ok(new
            //{
            //    WasUnknownRequest = hL7RequestInfo.WasUnknownRequest,
            //    ErrorMessage = hL7RequestInfo.ErrorMessage,
            //    ResponseMessage = parser.Encode(hL7RequestInfo.ResponseMessage)
            //});
            return Ok(parser.Encode(hL7RequestInfo.ResponseMessage));
        }
        catch (Exception ex)
        {
            return BadRequest($"Sever error {ex.GetHL7FuseInnerMostException().Message}.");
        }
    }
}
