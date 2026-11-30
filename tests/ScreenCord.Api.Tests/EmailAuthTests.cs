using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using ScreenCord.Api.Auth;
using ScreenCord.Api.Data;
using ScreenCord.Api.Endpoints;
using ScreenCord.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ScreenCord.Api.Tests;

public sealed class EmailAuthTests : IDisposable
{
    private const string Password = "senha-boa-123";

    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
    private readonly ApiFactory _factory;

    public EmailAuthTests()
    {
        _factory = new ApiFactory(new Dictionary<string, string?> { ["RateLimits:LoginPerMinute"] = "1000" }) { Time = _time };
    }

    public void Dispose() => _factory.Dispose();

    private HttpClient Client() => _factory.CreateClient();

    private async Task<T> QueryDbAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        using var scope = _factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<HttpResponseMessage> RegisterAsync(string username = "dani", string email = "Dani@Exemplo.com", string password = Password, string name = "Dani") =>
        Client().PostAsJsonAsync("/auth/email/register", new EmailRegisterRequest(name, username, email, password, "pt"));

    private async Task<LoginResponse> RegisterAndVerifyAsync(string username = "dani", string email = "dani@exemplo.com")
    {
        (await RegisterAsync(username, email)).EnsureSuccessStatusCode();
        var response = await Client().PostAsJsonAsync("/auth/email/verify", new EmailVerifyRequest(email, _factory.Email.LastCode!));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<LoginResponse>())!;
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ErrorResponse>())?.Code;

    [Fact]
    public async Task Cadastro_EnviaCodigoEConfirmarAbreASessao()
    {
        var register = await RegisterAsync();

        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);
        Assert.Equal("dani@exemplo.com", (await register.Content.ReadFromJsonAsync<EmailCodeSent>())!.Email);
        var mail = Assert.Single(_factory.Email.Sent);
        Assert.Equal("dani@exemplo.com", mail.To);
        Assert.Contains("código", mail.Subject); // idioma pedido: pt

        var verify = await Client().PostAsJsonAsync("/auth/email/verify", new EmailVerifyRequest("@dani", _factory.Email.LastCode!));
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        var login = (await verify.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.Equal(AccountKind.Email, login.User.Kind);
        Assert.Equal("0", login.User.DiscordId);
        Assert.Equal("dani", login.User.Username);
        Assert.Equal("Dani", login.User.GlobalName);

        var client = Client();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        var me = await client.GetFromJsonAsync<UserDto>("/me");
        Assert.Equal(login.User.Id, me!.Id);
        Assert.Equal(AccountKind.Email, me.Kind);
    }

    [Fact]
    public async Task SenhaECodigoSoFicamComoHash()
    {
        (await RegisterAsync()).EnsureSuccessStatusCode();
        var code = _factory.Email.LastCode!;

        var account = await QueryDbAsync(db => db.EmailAccounts.SingleAsync());
        var stored = await QueryDbAsync(db => db.EmailCodes.SingleAsync());
        Assert.DoesNotContain(Password, account.PasswordHash);
        Assert.StartsWith("pbkdf2-sha256$", account.PasswordHash);
        Assert.NotEqual(code, stored.CodeHash);
        Assert.Null(account.VerifiedAtUtc);
    }

    [Fact]
    public async Task LoginAntesDeConfirmar_Recusa403EReenviaOCodigo()
    {
        (await RegisterAsync()).EnsureSuccessStatusCode();
        _time.Now += TimeSpan.FromMinutes(2);

        var response = await Client().PostAsJsonAsync("/auth/email/login", new EmailLoginRequest("dani", Password));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("email_not_verified", await ErrorCodeAsync(response));
        Assert.Equal(2, _factory.Email.Sent.Count);
    }

    [Fact]
    public async Task Login_PorEmailOuPeloArroba()
    {
        var created = await RegisterAndVerifyAsync();

        foreach (var login in new[] { "DANI@exemplo.com", "@dani", "Dani" })
        {
            var response = await Client().PostAsJsonAsync("/auth/email/login", new EmailLoginRequest(login, Password));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(created.User.Id, (await response.Content.ReadFromJsonAsync<LoginResponse>())!.User.Id);
        }
    }

    [Fact]
    public async Task SenhaErradaEContaInexistente_DaoOMesmoErro()
    {
        await RegisterAndVerifyAsync();

        var wrong = await Client().PostAsJsonAsync("/auth/email/login", new EmailLoginRequest("dani@exemplo.com", "outra-senha"));
        var missing = await Client().PostAsJsonAsync("/auth/email/login", new EmailLoginRequest("ninguem@exemplo.com", Password));

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal("invalid_credentials", await ErrorCodeAsync(wrong));
        Assert.Equal("invalid_credentials", await ErrorCodeAsync(missing));
    }

    [Fact]
    public async Task SenhasErradasSeguidas_BloqueiamAContaPorUmTempo()
    {
        await RegisterAndVerifyAsync();
        for (var i = 0; i < EmailAuthEndpoints.MaxFailedLogins; i++)
        {
            await Client().PostAsJsonAsync("/auth/email/login", new EmailLoginRequest("dani", "errada-" + i));
        }

        var locked = await Client().PostAsJsonAsync("/auth/email/login", new EmailLoginRequest("dani", Password));
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.Equal("account_locked", await ErrorCodeAsync(locked));

        _time.Now += EmailAuthEndpoints.LockoutDuration;
        var after = await Client().PostAsJsonAsync("/auth/email/login", new EmailLoginRequest("dani", Password));
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Theory]
    [InlineData("outra@exemplo.com", "dani", "username_taken")]
    [InlineData("dani@exemplo.com", "outro", "email_taken")]
    [InlineData("outra@exemplo.com", "ana.silva", "username_taken")] // nome de usuário de uma conta do Discord
    public async Task Cadastro_RecusaEmailOuNomeDeUsuarioEmUso(string email, string username, string expected)
    {
        await _factory.LoginAsync("token-ana");
        await RegisterAndVerifyAsync();

        var response = await RegisterAsync(username, email);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(expected, await ErrorCodeAsync(response));
    }

    [Fact]
    public async Task CadastroAbandonado_LiberaEmailEArrobaDepoisDeUmDia()
    {
        (await RegisterAsync()).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await RegisterAsync()).StatusCode);

        _time.Now += EmailAuthEndpoints.UnverifiedLifetime;
        var again = await RegisterAsync();

        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        Assert.Equal(1, await QueryDbAsync(db => db.Users.CountAsync()));
    }

    [Theory]
    [InlineData("", "dani", "dani@exemplo.com", Password, "invalid_name")]
    [InlineData("Dani", "d", "dani@exemplo.com", Password, "invalid_username")]
    [InlineData("Dani", "dani silva", "dani@exemplo.com", Password, "invalid_username")]
    [InlineData("Dani", "dâni", "dani@exemplo.com", Password, "invalid_username")]
    [InlineData("Dani", "dani", "dani.exemplo.com", Password, "invalid_email")]
    [InlineData("Dani", "dani", "dani@exemplo", Password, "invalid_email")]
    [InlineData("Dani", "dani", "dani@exemplo.com", "curta", "invalid_password")]
    public async Task Cadastro_ValidaOsCampos(string name, string username, string email, string password, string expected)
    {
        var response = await RegisterAsync(username, email, password, name);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(expected, await ErrorCodeAsync(response));
        Assert.Empty(_factory.Email.Sent);
    }

    [Fact]
    public async Task CodigoErrado_PerdeAValidadeDepoisDeCincoTentativas()
    {
        (await RegisterAsync()).EnsureSuccessStatusCode();
        var code = _factory.Email.LastCode!;
        var wrong = code == "000000" ? "111111" : "000000";

        for (var i = 0; i < EmailAuthEndpoints.MaxCodeAttempts; i++)
        {
            var attempt = await Client().PostAsJsonAsync("/auth/email/verify", new EmailVerifyRequest("dani", wrong));
            Assert.Equal("invalid_code", await ErrorCodeAsync(attempt));
        }

        var right = await Client().PostAsJsonAsync("/auth/email/verify", new EmailVerifyRequest("dani", code));
        Assert.Equal(HttpStatusCode.BadRequest, right.StatusCode);
    }

    [Fact]
    public async Task CodigoVencido_NaoVale()
    {
        (await RegisterAsync()).EnsureSuccessStatusCode();
        _time.Now += EmailAuthEndpoints.CodeLifetime;

        var response = await Client().PostAsJsonAsync("/auth/email/verify", new EmailVerifyRequest("dani", _factory.Email.LastCode!));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Reenvio_EsperaUmMinutoEntreCodigosESempreResponde202()
    {
        (await RegisterAsync()).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Accepted, (await Client().PostAsJsonAsync("/auth/email/resend", new EmailCodeRequest("dani"))).StatusCode);
        Assert.Single(_factory.Email.Sent);

        _time.Now += EmailAuthEndpoints.ResendInterval;
        await Client().PostAsJsonAsync("/auth/email/resend", new EmailCodeRequest("dani", "es"));
        Assert.Equal(2, _factory.Email.Sent.Count);
        Assert.Contains("código", _factory.Email.Sent[^1].Subject); // es: "tu código es"
        Assert.Contains("tu código", _factory.Email.Sent[^1].Subject);

        Assert.Equal(HttpStatusCode.Accepted, (await Client().PostAsJsonAsync("/auth/email/resend", new EmailCodeRequest("ninguem@exemplo.com"))).StatusCode);
        Assert.Equal(2, _factory.Email.Sent.Count);
    }

    [Fact]
    public async Task RecuperacaoDeSenha_TrocaASenhaEEncerraAsOutrasSessoes()
    {
        var first = await RegisterAndVerifyAsync();
        var old = Client();
        old.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", first.Token);

        var forgot = await Client().PostAsJsonAsync("/auth/email/forgot", new EmailCodeRequest("dani@exemplo.com"));
        Assert.Equal(HttpStatusCode.Accepted, forgot.StatusCode);
        Assert.Contains("recuperação", _factory.Email.Sent[^1].Subject);

        var reset = await Client().PostAsJsonAsync("/auth/email/reset", new PasswordResetRequest("dani@exemplo.com", _factory.Email.LastCode!, "senha-nova-456"));
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await old.GetAsync("/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Client().PostAsJsonAsync("/auth/email/login", new EmailLoginRequest("dani", Password))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await Client().PostAsJsonAsync("/auth/email/login", new EmailLoginRequest("dani", "senha-nova-456"))).StatusCode);
    }

    [Fact]
    public async Task RecuperacaoDeContaInexistente_Responde202SemEnviar()
    {
        var response = await Client().PostAsJsonAsync("/auth/email/forgot", new EmailCodeRequest("ninguem@exemplo.com"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Empty(_factory.Email.Sent);
    }

    [Fact]
    public async Task RecuperacaoComSenhaNovaCurta_NaoGastaOCodigo()
    {
        await RegisterAndVerifyAsync();
        await Client().PostAsJsonAsync("/auth/email/forgot", new EmailCodeRequest("dani"));
        var code = _factory.Email.LastCode!;

        var shortPassword = await Client().PostAsJsonAsync("/auth/email/reset", new PasswordResetRequest("dani", code, "curta"));
        Assert.Equal("invalid_password", await ErrorCodeAsync(shortPassword));

        var ok = await Client().PostAsJsonAsync("/auth/email/reset", new PasswordResetRequest("dani", code, "senha-nova-456"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task SemSmtp_CadastroResponde503()
    {
        _factory.Email.IsAvailable = false;

        var response = await RegisterAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("email_unavailable", await ErrorCodeAsync(response));
    }

    [Fact]
    public async Task FalhaNoEnvio_NaoDerrubaOCadastro()
    {
        _factory.Email.Fail = true;

        var response = await RegisterAsync();

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(1, await QueryDbAsync(db => db.EmailAccounts.CountAsync()));
    }

    [Fact]
    public async Task ContaComEmail_AparecesNaBuscaSoDepoisDeConfirmada()
    {
        var (ana, _) = await _factory.LoginAsync("token-ana");
        (await RegisterAsync()).EnsureSuccessStatusCode();

        Assert.Empty((await ana.GetFromJsonAsync<List<UserDto>>("/users/search?q=dani"))!);

        await Client().PostAsJsonAsync("/auth/email/verify", new EmailVerifyRequest("dani", _factory.Email.LastCode!));
        var found = Assert.Single((await ana.GetFromJsonAsync<List<UserDto>>("/users/search?q=dani"))!);
        Assert.Equal(AccountKind.Email, found.Kind);
        Assert.Equal("0", found.DiscordId);
    }

    [Fact]
    public async Task ContaDoDiscord_ContinuaComOTipoDiscord()
    {
        var (_, user) = await _factory.LoginAsync("token-ana");

        Assert.Equal(AccountKind.Discord, user.Kind);
        Assert.Equal("1001", user.DiscordId);
    }

    [Fact]
    public async Task ContaComEmail_NaoAtualizaPeloDiscord()
    {
        var login = await RegisterAndVerifyAsync();
        var client = Client();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);

        var response = await client.PostAsJsonAsync("/me/discord", new DiscordLoginRequest("token-ana"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public void Hash_ConfereSoASenhaCerta()
    {
        var hash = PasswordHasher.Hash("uma senha", iterations: 1000);

        Assert.True(PasswordHasher.Verify("uma senha", hash));
        Assert.False(PasswordHasher.Verify("outra senha", hash));
        Assert.False(PasswordHasher.Verify("uma senha", "lixo"));
        Assert.True(PasswordHasher.NeedsRehash(hash));
        Assert.False(PasswordHasher.NeedsRehash(PasswordHasher.Hash("uma senha")));
    }
}
