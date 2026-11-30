using System.Net.Mail;
using ScreenCord.Api.Auth;

namespace ScreenCord.Api.Tests;

public class EmailTemplatesTests
{
    public static TheoryData<string> Languages => new() { "pt", "en", "es" };

    [Theory]
    [MemberData(nameof(Languages))]
    public void Codigo_VemNoTextoENoHtml_NoIdiomaDaConta(string language)
    {
        foreach (var message in new[]
        {
            EmailTemplates.VerifyCode("dani@exemplo.com", "Dani", "123456", language),
            EmailTemplates.ResetCode("dani@exemplo.com", "Dani", "123456", language),
        })
        {
            Assert.Contains("123456", message.Text);
            Assert.NotNull(message.Html);
            Assert.Contains("123456", message.Html);
            Assert.Contains($"<html lang=\"{language}\">", message.Html);
            Assert.Contains("Dani", message.Html);
        }
    }

    [Fact]
    public void Html_EscapaONome_QueAPessoaEscolheu()
    {
        var message = EmailTemplates.VerifyCode("dani@exemplo.com", "<a href=\"https://mal.example\">Dani</a>", "123456", "pt");

        Assert.DoesNotContain("<a href", message.Html);
        Assert.Contains("&lt;a href=", message.Html);
    }

    [Fact]
    public void Html_ESimples_SemImagensLinksNemScripts()
    {
        // O que mais pesa nos filtros de spam num e-mail transacional: imagens, links, scripts e texto escondido.
        var html = EmailTemplates.ResetCode("dani@exemplo.com", "Dani", "123456", "en").Html!;

        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("display:none", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Mensagem_SaiComoMultipartAlternative_TextoEHtml()
    {
        var directory = Directory.CreateTempSubdirectory("screencord-mail-");
        try
        {
            var options = new SmtpOptions { Host = "localhost", FromAddress = "screencord@miguelsoeth.online" };
            using var mail = SmtpEmailSender.CreateMailMessage(options, EmailTemplates.VerifyCode("dani@exemplo.com", "Dani", "123456", "pt"));
            using var client = new SmtpClient
            {
                DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory,
                PickupDirectoryLocation = directory.FullName,
            };
            client.Send(mail);

            var eml = File.ReadAllText(Assert.Single(directory.GetFiles("*.eml")).FullName);
            Assert.Contains("multipart/alternative", eml);
            Assert.Contains("text/plain; charset=utf-8", eml);
            Assert.Contains("text/html; charset=utf-8", eml);
            Assert.True(eml.IndexOf("text/plain", StringComparison.Ordinal) < eml.IndexOf("text/html", StringComparison.Ordinal),
                "o texto puro vem antes do HTML (o último é o preferido)");
            Assert.Contains("From: \"ScreenCord\" <screencord@miguelsoeth.online>", eml);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
