using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Options;

namespace ScreenCord.Api.Auth;

/// <summary>Servidor SMTP dos e-mails das contas (código de confirmação e de recuperação da senha).</summary>
public sealed class SmtpOptions
{
    public const string SectionName = "Smtp";

    public string Host { get; set; } = "";

    /// <summary>587 com STARTTLS (o padrão). A conexão sempre exige TLS.</summary>
    public int Port { get; set; } = 587;

    public string Username { get; set; } = "";

    /// <summary>Senha ou chave SMTP. Fica só no <c>api.env</c> do VPS (<c>Smtp__Password</c>) ou no <c>appsettings.Local.json</c>.</summary>
    public string Password { get; set; } = "";

    /// <summary>Remetente (precisa estar autorizado no provedor, ex.: domínio autenticado no Brevo).</summary>
    public string FromAddress { get; set; } = "";

    public string FromName { get; set; } = "ScreenCord";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(FromAddress);
}

/// <summary>Um e-mail: o texto puro sempre; o HTML, se houver, vai junto como alternativa (o cliente escolhe).</summary>
public sealed record EmailMessage(string To, string Subject, string Text, string? Html = null);

public interface IEmailSender
{
    /// <summary>O servidor tem como mandar e-mails (sem isso, cadastro e recuperação respondem 503).</summary>
    bool IsAvailable { get; }

    Task SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

public sealed class SmtpEmailSender(IOptions<SmtpOptions> options) : IEmailSender
{
    public bool IsAvailable => options.Value.IsConfigured;

    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        var smtp = options.Value;
        using var client = new SmtpClient(smtp.Host, smtp.Port)
        {
            EnableSsl = true,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = 15_000,
            Credentials = string.IsNullOrEmpty(smtp.Username) ? null : new NetworkCredential(smtp.Username, smtp.Password),
        };

        using var mail = CreateMailMessage(smtp, message);
        await client.SendMailAsync(mail, cancellationToken);
    }

    public static MailMessage CreateMailMessage(SmtpOptions smtp, EmailMessage message)
    {
        var mail = new MailMessage(new MailAddress(smtp.FromAddress, smtp.FromName), new MailAddress(message.To))
        {
            Subject = message.Subject,
            Body = message.Text,
            IsBodyHtml = false,
            BodyEncoding = System.Text.Encoding.UTF8,
            BodyTransferEncoding = System.Net.Mime.TransferEncoding.QuotedPrintable,
            SubjectEncoding = System.Text.Encoding.UTF8,
        };

        // multipart/alternative: texto puro primeiro e o HTML como a versão preferida. Ter os dois, com o mesmo
        // conteúdo, conta a favor nos filtros de spam.
        if (message.Html is { } html)
        {
            var view = AlternateView.CreateAlternateViewFromString(html, System.Text.Encoding.UTF8, System.Net.Mime.MediaTypeNames.Text.Html);
            view.TransferEncoding = System.Net.Mime.TransferEncoding.QuotedPrintable;
            mail.AlternateViews.Add(view);
        }

        return mail;
    }
}

/// <summary>
/// Em desenvolvimento sem SMTP: o código aparece no log da API em vez de ir por e-mail. Só é registrado no ambiente
/// Development (códigos nunca vão para o log em produção).
/// </summary>
public sealed class DevelopmentEmailSender(ILogger<DevelopmentEmailSender> logger) : IEmailSender
{
    public bool IsAvailable => true;

    public Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        // Information, não Warning: Warning vai para o painel /admin (ErrorEvents), e o código não pode parar lá.
        logger.LogInformation("SMTP não configurado (Development): e-mail para {To} não enviado.\n{Subject}\n{Text}", message.To, message.Subject, message.Text);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Textos dos e-mails, nos três idiomas do aplicativo. Cada e-mail sai com texto puro e uma versão HTML com o mesmo
/// conteúdo (multipart/alternative). O HTML é de propósito simples, para não parecer spam: fundo claro, uma coluna em
/// tabela, estilos inline, sem imagens, sem links, sem texto escondido e sem scripts ou fontes externas.
/// </summary>
public static class EmailTemplates
{
    private sealed record Parts(string Lang, string Subject, string Greeting, string Intro, string Validity, string Ignore);

    public static EmailMessage VerifyCode(string to, string name, string code, string language) => Build(to, code, language switch
    {
        "pt" => new("pt", $"ScreenCord: seu código é {code}", $"Olá, {name}!",
            "Use este código para confirmar seu e-mail no ScreenCord:", "Ele vale por 15 minutos.",
            "Se você não criou uma conta, ignore este e-mail."),
        "es" => new("es", $"ScreenCord: tu código es {code}", $"¡Hola, {name}!",
            "Usa este código para confirmar tu correo en ScreenCord:", "Es válido por 15 minutos.",
            "Si no creaste una cuenta, ignora este correo."),
        _ => new("en", $"ScreenCord: your code is {code}", $"Hi, {name}!",
            "Use this code to confirm your email on ScreenCord:", "It is valid for 15 minutes.",
            "If you did not create an account, ignore this email."),
    });

    public static EmailMessage ResetCode(string to, string name, string code, string language) => Build(to, code, language switch
    {
        "pt" => new("pt", $"ScreenCord: recuperação de senha ({code})", $"Olá, {name}!",
            "Recebemos um pedido para trocar a senha da sua conta do ScreenCord. Use este código no aplicativo:",
            "Ele vale por 15 minutos.", "Se não foi você, ignore este e-mail: a senha continua a mesma."),
        "es" => new("es", $"ScreenCord: recuperación de contraseña ({code})", $"¡Hola, {name}!",
            "Recibimos una solicitud para cambiar la contraseña de tu cuenta de ScreenCord. Usa este código en la aplicación:",
            "Es válido por 15 minutos.", "Si no fuiste tú, ignora este correo: la contraseña sigue siendo la misma."),
        _ => new("en", $"ScreenCord: password reset ({code})", $"Hi, {name}!",
            "We received a request to change the password of your ScreenCord account. Use this code in the app:",
            "It is valid for 15 minutes.", "If it was not you, ignore this email: your password stays the same."),
    });

    private static EmailMessage Build(string to, string code, Parts parts)
    {
        var text = $"{parts.Greeting}\n\n{parts.Intro}\n\n    {code}\n\n{parts.Validity} {parts.Ignore}\n\nScreenCord";
        return new EmailMessage(to, parts.Subject, text, Html(code, parts));
    }

    /// <summary>
    /// A versão HTML. Tudo que vem de fora (o nome que a pessoa escolheu) passa pelo <see cref="WebUtility.HtmlEncode"/>:
    /// sem isso, um nome com tags viraria HTML dentro do e-mail.
    /// </summary>
    private static string Html(string code, Parts parts)
    {
        static string E(string value) => WebUtility.HtmlEncode(value);
        const string font = "font-family:Segoe UI,Helvetica,Arial,sans-serif;";
        return $$"""
            <!DOCTYPE html>
            <html lang="{{parts.Lang}}">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{E(parts.Subject)}}</title>
            </head>
            <body style="margin:0;padding:0;background-color:#f4f5f9;">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="background-color:#f4f5f9;">
            <tr><td align="center" style="padding:32px 16px;">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="max-width:480px;background-color:#ffffff;border:1px solid #e3e5ee;border-radius:12px;">
            <tr><td style="padding:28px 32px 0 32px;{{font}}font-size:22px;font-weight:bold;color:#14151c;">Screen<span style="color:#4c5bff;">Cord</span></td></tr>
            <tr><td style="padding:20px 32px 0 32px;{{font}}font-size:16px;line-height:24px;color:#14151c;">{{E(parts.Greeting)}}</td></tr>
            <tr><td style="padding:8px 32px 0 32px;{{font}}font-size:15px;line-height:22px;color:#3d4050;">{{E(parts.Intro)}}</td></tr>
            <tr><td align="center" style="padding:20px 32px;">
            <div style="display:inline-block;padding:14px 24px;background-color:#eef0ff;border-radius:8px;font-family:Consolas,Menlo,monospace;font-size:30px;font-weight:bold;letter-spacing:6px;color:#2b33b8;">{{E(code)}}</div>
            </td></tr>
            <tr><td style="padding:0 32px 28px 32px;{{font}}font-size:13px;line-height:20px;color:#6b6f80;">{{E(parts.Validity)}} {{E(parts.Ignore)}}</td></tr>
            </table>
            <p style="margin:16px 0 0 0;{{font}}font-size:12px;color:#9a9db0;">ScreenCord</p>
            </td></tr>
            </table>
            </body>
            </html>
            """;
    }
}
