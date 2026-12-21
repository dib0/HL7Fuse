using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.Tokens.Saml2;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.Encodings.Web;
using System.Xml;

namespace HL7FuseWebApi
{
    public class Saml2AuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        private readonly IConfiguration _configuration;

        public Saml2AuthenticationHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder,
            IConfiguration configuration)
            : base(options, logger, encoder)
        {
            _configuration = configuration;
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            // 1. Verifica presenza header Authorization
            if (!Request.Headers.TryGetValue("Authorization", out var authHeaderValues))
                return Task.FromResult(AuthenticateResult.NoResult());

            string authHeader = authHeaderValues.ToString();
            string rawAssertion;

            // Accetta "Bearer <base64>", "Saml2 <base64>" oppure "SAML <base64>"
            if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                rawAssertion = authHeader["Bearer ".Length..].Trim();
            else if (authHeader.StartsWith("Saml2 ", StringComparison.OrdinalIgnoreCase))
                rawAssertion = authHeader["Saml2 ".Length..].Trim();
            else if (authHeader.StartsWith("SAML ", StringComparison.OrdinalIgnoreCase))
                rawAssertion = authHeader["SAML ".Length..].Trim();
            else
                return Task.FromResult(AuthenticateResult.Fail("Schema Authorization non supportato. Usa Bearer, Saml2 o SAML."));

            if (string.IsNullOrWhiteSpace(rawAssertion))
                return Task.FromResult(AuthenticateResult.Fail("Asserzione SAML2 vuota."));

            try
            {
                var samlSettings = _configuration.GetSection("Saml2");

                // 2. Decodifica Base64 / Base64Url -> XML
                string base64 = rawAssertion.Replace('-', '+').Replace('_', '/');
                switch (base64.Length % 4)
                {
                    case 2: base64 += "=="; break;
                    case 3: base64 += "="; break;
                }
                string samlXml = Encoding.UTF8.GetString(Convert.FromBase64String(base64));

                // 3. Legge i Thumbprint autorizzati
                var allowedThumbprints = (samlSettings["AllowedCertificateThumbprints"] ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(t => t.Replace(" ", "").ToUpperInvariant())
                    .ToHashSet();

                // 4. Carica l'XML e verifica la firma crittografica tramite SignedXml (supporta SHA-1 e chiavi 1024-bit)
                var xmlDoc = new XmlDocument { PreserveWhitespace = true };
                xmlDoc.LoadXml(samlXml);

                var certNode = xmlDoc.GetElementsByTagName("X509Certificate", "*").Cast<XmlNode>().FirstOrDefault();
                if (certNode == null || string.IsNullOrWhiteSpace(certNode.InnerText))
                    throw new SecurityTokenInvalidSignatureException("Certificato X509 mancante nell'asserzione SAML2.");

                var cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(certNode.InnerText.Trim()));
                ValidateThumbprint(cert, allowedThumbprints);

                var signatureNode = xmlDoc.GetElementsByTagName("Signature", "*").Cast<XmlElement>().FirstOrDefault();
                if (signatureNode == null)
                    throw new SecurityTokenInvalidSignatureException("Nodo Signature mancante nell'asserzione SAML2.");

                var signedXml = new SignedXml(xmlDoc);
                signedXml.LoadXml(signatureNode);

                if (!signedXml.CheckSignature(cert, true))
                    throw new SecurityTokenInvalidSignatureException("La firma digitale dell'asserzione SAML2 non è valida.");

                // 5. Legge il token SAML2 ed estrae l'asserzione
                var samlHandler = new Saml2SecurityTokenHandler();
                Saml2SecurityToken samlToken = samlHandler.ReadSaml2Token(samlXml);
                var assertion = samlToken.Assertion;

                // 6. Validazione Issuer
                bool validateIssuer = samlSettings.GetValue<bool>("ValidateIssuer", true);
                if (validateIssuer)
                {
                    string? expectedIssuer = samlSettings["Issuer"];
                    if (!string.Equals(assertion.Issuer?.Value, expectedIssuer, StringComparison.Ordinal))
                        throw new SecurityTokenInvalidIssuerException($"Issuer non valido. Atteso: '{expectedIssuer}', Ricevuto: '{assertion.Issuer?.Value}'.");
                }

                // 7. Validazione Scadenza (Lifetime)
                bool validateLifetime = samlSettings.GetValue<bool>("ValidateLifetime", true);
                if (validateLifetime && assertion.Conditions != null)
                {
                    DateTime now = DateTime.UtcNow;
                    TimeSpan clockSkew = TimeSpan.FromMinutes(2);

                    if (assertion.Conditions.NotBefore.HasValue && now < assertion.Conditions.NotBefore.Value.ToUniversalTime().Subtract(clockSkew))
                        throw new SecurityTokenNotYetValidException($"Token SAML2 non ancora valido (NotBefore: {assertion.Conditions.NotBefore:O}).");

                    if (assertion.Conditions.NotOnOrAfter.HasValue && now >= assertion.Conditions.NotOnOrAfter.Value.ToUniversalTime().Add(clockSkew))
                        throw new SecurityTokenExpiredException($"Token SAML2 scaduto (NotOnOrAfter: {assertion.Conditions.NotOnOrAfter:O}).");
                }

                // 8. Validazione Audience (disaccoppiata: RequireAudience vs ValidateAudience)
                bool requireAudience = samlSettings.GetValue<bool>("RequireAudience", false);
                bool validateAudience = samlSettings.GetValue<bool>("ValidateAudience", false);
                var audiences = assertion.Conditions?.AudienceRestrictions?.SelectMany(ar => ar.Audiences).ToList() ?? new List<string>();

                if (requireAudience && audiences.Count == 0)
                    throw new SecurityTokenInvalidAudienceException("AudienceRestriction obbligatorio ma assente nel token SAML2.");

                if (validateAudience && audiences.Count > 0)
                {
                    string? expectedAudience = samlSettings["Audience"];
                    if (!audiences.Any(a => string.Equals(a, expectedAudience, StringComparison.Ordinal)))
                        throw new SecurityTokenInvalidAudienceException($"Audience non valida. Attesa: '{expectedAudience}'.");
                }
                // 9. Costruisce i Claims per ASP.NET Core (NameID + attributi SAML)
                var claims = new List<Claim>();
                if (!string.IsNullOrEmpty(assertion.Subject?.NameId?.Value))
                {
                    claims.Add(new Claim(ClaimTypes.NameIdentifier, assertion.Subject.NameId.Value));
                    claims.Add(new Claim(ClaimTypes.Name, assertion.Subject.NameId.Value));
                }

                foreach (var attrStatement in assertion.Statements.OfType<Saml2AttributeStatement>())
                {
                    foreach (var attr in attrStatement.Attributes)
                    {
                        foreach (var val in attr.Values)
                        {
                            if (!string.IsNullOrEmpty(val))
                                claims.Add(new Claim(attr.Name, val));
                        }
                    }
                }

                var identity = new ClaimsIdentity(claims, Scheme.Name);
                var principal = new ClaimsPrincipal(identity);

                var ticket = new AuthenticationTicket(principal, Scheme.Name);
                return Task.FromResult(AuthenticateResult.Success(ticket));
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Autenticazione SAML2 fallita su chiamata diretta.");
                return Task.FromResult(AuthenticateResult.Fail($"Asserzione SAML2 non valida: {ex.Message}"));
            }
        }

        private static void ValidateThumbprint(X509Certificate2 cert, HashSet<string> allowedThumbprints)
        {
            if (allowedThumbprints.Count > 0 && !allowedThumbprints.Contains(cert.Thumbprint.ToUpperInvariant()))
            {
                throw new SecurityTokenValidationException($"Certificato SAML non autorizzato (Thumbprint: {cert.Thumbprint}).");
            }
        }

        protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.StatusCode = 401;
            Response.ContentType = "application/json";
            var authResult = await HandleAuthenticateOnceAsync();
            string errorDetail = authResult.Failure?.Message ?? "Header Authorization mancante.";
            await Response.WriteAsJsonAsync(new { message = "Unauthorized", detail = errorDetail });
        }
    }
}
