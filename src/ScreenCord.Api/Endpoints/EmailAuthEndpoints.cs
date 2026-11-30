using System.Security.Cryptography;
using System.Text;
using ScreenCord.Api.Auth;
using ScreenCord.Api.Data;
using ScreenCord.Contracts;
using Microsoft.EntityFrameworkCore;

namespace ScreenCord.Api.Endpoints;

/// <summary>
/// Contas sem Discord: nome de exibição, nome de usuário, e-mail e senha. O cadastro manda um código de 6 dígitos ao e-mail, e a conta
/// só entra (e só aparece na busca de amigos) depois de confirmá-lo. A senha esquecida se troca por outro código.
/// </summary>
public static class EmailAuthEndpoints
{
    /// <summary>Validade dos códigos enviados por e-mail.</summary>
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(15);

    /// <summary>Um código novo por conta e finalidade a cada minuto, no máximo (o pedido seguinte responde igual, sem enviar).</summary>
    public static readonly TimeSpan ResendInterval = TimeSpan.FromSeconds(60);

    /// <summary>Tentativas erradas que um código aguenta antes de deixar de valer.</summary>
    public const int MaxCodeAttempts = 5;

    /// <summary>Senhas erradas seguidas até a conta ficar bloqueada por <see cref="LockoutDuration"/>.</summary>
    public const int MaxFailedLogins = 10;

    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    /// <summary>Cadastro não confirmado depois disso libera o e-mail e o nome de usuário para outro cadastro.</summary>
    public static readonly TimeSpan UnverifiedLifetime = TimeSpan.FromHours(24);

    public static void MapEmailAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/auth/email").WithTags("Autenticação").RequireRateLimiting(AuthEndpoints.LoginRateLimitPolicy);

        auth.MapPost("/register", RegisterAsync)
            .WithSummary("Cria uma conta com e-mail e senha")
            .WithDescription("Grava a conta ainda sem confirmação e envia um código de 6 dígitos ao e-mail; a conta entra por POST /auth/email/verify.")
            .Produces<EmailCodeSent>(StatusCodes.Status202Accepted)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<ErrorResponse>(StatusCodes.Status503ServiceUnavailable);

        auth.MapPost("/verify", VerifyAsync)
            .WithSummary("Confirma o e-mail com o código e abre a sessão")
            .Produces<LoginResponse>()
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest);

        auth.MapPost("/resend", ResendAsync)
            .WithSummary("Envia outro código de confirmação")
            .WithDescription("Sempre 202, exista a conta ou não.")
            .Produces(StatusCodes.Status202Accepted)
            .Produces<ErrorResponse>(StatusCodes.Status503ServiceUnavailable);

        auth.MapPost("/login", LoginAsync)
            .WithSummary("Entra com e-mail (ou nome de usuário) e senha")
            .WithDescription("403 email_not_verified quando a senha está certa mas o e-mail ainda não foi confirmado (um código novo é enviado).")
            .Produces<LoginResponse>()
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ErrorResponse>(StatusCodes.Status429TooManyRequests);

        auth.MapPost("/forgot", ForgotAsync)
            .WithSummary("Envia um código para trocar a senha")
            .WithDescription("Sempre 202, exista a conta ou não.")
            .Produces(StatusCodes.Status202Accepted)
            .Produces<ErrorResponse>(StatusCodes.Status503ServiceUnavailable);

        auth.MapPost("/reset", ResetAsync)
            .WithSummary("Troca a senha com o código de recuperação e abre a sessão")
            .WithDescription("Encerra todas as outras sessões da conta.")
            .Produces<LoginResponse>()
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> RegisterAsync(
        EmailRegisterRequest request,
        AppDbContext db,
        IEmailSender email,
        TimeProvider time,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (!email.IsAvailable)
        {
            return EmailUnavailable();
        }

        if (EmailAccountRules.NormalizeName(request.Name) is not { } name)
        {
            return ApiResults.Error(StatusCodes.Status400BadRequest, "invalid_name", $"O nome precisa ter de 1 a {EmailAccountRules.MaxNameLength} caracteres.");
        }

        if (EmailAccountRules.NormalizeUsername(request.Username) is not { } username)
        {
            return ApiResults.Error(StatusCodes.Status400BadRequest, "invalid_username",
                $"O nome de usuário precisa ter de {EmailAccountRules.MinUsernameLength} a {EmailAccountRules.MaxUsernameLength} caracteres: letras sem acento, números, _ e ponto.");
        }

        if (EmailAccountRules.NormalizeEmail(request.Email) is not { } address)
        {
            return ApiResults.Error(StatusCodes.Status400BadRequest, "invalid_email", "E-mail inválido.");
        }

        if (!EmailAccountRules.IsValidPassword(request.Password))
        {
            return InvalidPassword();
        }

        var now = time.GetUtcNow();
        var logger = loggerFactory.CreateLogger("Auth");

        // Cadastro abandonado (não confirmado há mais de um dia) não segura o e-mail nem o nome de usuário de ninguém.
        var stale = (await db.EmailAccounts
                .Where(a => a.VerifiedAtUtc == null && (a.Email == address || a.Username == username))
                .ToListAsync(cancellationToken))
            .Where(a => a.CreatedAtUtc <= now - UnverifiedLifetime)
            .Select(a => a.UserId)
            .ToList();
        if (stale.Count > 0)
        {
            await db.Users.Where(u => stale.Contains(u.Id)).ExecuteDeleteAsync(cancellationToken);
        }

        if (await db.EmailAccounts.AnyAsync(a => a.Email == address, cancellationToken))
        {
            return ApiResults.Error(StatusCodes.Status409Conflict, "email_taken", "Já existe uma conta com este e-mail. Entre ou recupere a senha.");
        }

        // O nome de usuário também não pode repetir o de uma conta do Discord que já está aqui.
        if (await db.EmailAccounts.AnyAsync(a => a.Username == username, cancellationToken) ||
            await db.Users.AnyAsync(u => u.Username.ToLower() == username, cancellationToken))
        {
            return ApiResults.Error(StatusCodes.Status409Conflict, "username_taken", "Este nome de usuário já está em uso. Escolha outro.");
        }

        var user = new User
        {
            Id = Guid.NewGuid(),
            DiscordId = User.NewEmailAccountKey(),
            Username = username,
            GlobalName = name,
            Discriminator = "0",
            Kind = AccountKind.Email,
            CreatedAtUtc = now,
            LastLoginAtUtc = now,
        };
        var account = new EmailAccount
        {
            UserId = user.Id,
            Email = address,
            Username = username,
            PasswordHash = PasswordHasher.Hash(request.Password),
            Language = EmailAccountRules.NormalizeLanguage(request.Language),
            CreatedAtUtc = now,
        };
        db.Users.Add(user);
        db.EmailAccounts.Add(account);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Dois cadastros simultâneos com o mesmo e-mail ou nome de usuário: o índice único barra o segundo.
            return ApiResults.Error(StatusCodes.Status409Conflict, "conflict", "Este e-mail ou nome de usuário acabou de ser usado. Tente outro.");
        }

        logger.LogInformation("Conta com e-mail criada: {UserId}.", user.Id);
        await SendCodeAsync(db, email, user, account, EmailCodePurpose.Verify, now, logger, cancellationToken, throttle: false);
        return Results.Json(new EmailCodeSent(address), statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> VerifyAsync(
        EmailVerifyRequest request,
        AppDbContext db,
        TimeProvider time,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (!EmailAccountRules.IsValidCode(request.Code) ||
            await FindAsync(db, request.Login, cancellationToken) is not ({ } user, { } account) ||
            account.VerifiedAtUtc is not null ||
            !await CheckCodeAsync(db, user.Id, EmailCodePurpose.Verify, request.Code, now, cancellationToken))
        {
            return InvalidCode();
        }

        account.VerifiedAtUtc = now;
        user.LastLoginAtUtc = now;
        return await AuthEndpoints.IssueSessionAsync(db, user, now, configuration, cancellationToken);
    }

    private static async Task<IResult> ResendAsync(
        EmailCodeRequest request,
        AppDbContext db,
        IEmailSender email,
        TimeProvider time,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (!email.IsAvailable)
        {
            return EmailUnavailable();
        }

        if (await FindAsync(db, request.Login, cancellationToken) is ({ } user, { } account) && account.VerifiedAtUtc is null)
        {
            ApplyLanguage(account, request.Language);
            await SendCodeAsync(db, email, user, account, EmailCodePurpose.Verify, time.GetUtcNow(), loggerFactory.CreateLogger("Auth"), cancellationToken);
        }

        return Results.Accepted();
    }

    private static async Task<IResult> LoginAsync(
        EmailLoginRequest request,
        AppDbContext db,
        IEmailSender email,
        TimeProvider time,
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Login) || request.Login.Length > EmailAccountRules.MaxEmailLength ||
            request.Password is not { Length: > 0 and <= EmailAccountRules.MaxPasswordLength })
        {
            return InvalidCredentials();
        }

        var now = time.GetUtcNow();
        if (await FindAsync(db, request.Login, cancellationToken) is not ({ } user, { } account))
        {
            // Mesmo tempo de quem existe: a resposta não diz se a conta existe.
            PasswordHasher.VerifyDummy(request.Password);
            return InvalidCredentials();
        }

        if (account.LockedUntilUtc is { } locked && locked > now)
        {
            return ApiResults.Error(StatusCodes.Status429TooManyRequests, "account_locked", "Muitas tentativas com a senha errada. Tente de novo em alguns minutos.");
        }

        var logger = loggerFactory.CreateLogger("Auth");
        if (!PasswordHasher.Verify(request.Password, account.PasswordHash))
        {
            account.FailedLogins++;
            if (account.FailedLogins >= MaxFailedLogins)
            {
                account.FailedLogins = 0;
                account.LockedUntilUtc = now + LockoutDuration;
                logger.LogWarning("Conta {UserId} bloqueada por senhas erradas.", user.Id);
            }

            await db.SaveChangesAsync(cancellationToken);
            return InvalidCredentials();
        }

        account.FailedLogins = 0;
        account.LockedUntilUtc = null;
        if (PasswordHasher.NeedsRehash(account.PasswordHash))
        {
            account.PasswordHash = PasswordHasher.Hash(request.Password);
        }

        if (account.VerifiedAtUtc is null)
        {
            ApplyLanguage(account, request.Language);
            await db.SaveChangesAsync(cancellationToken);
            if (email.IsAvailable)
            {
                await SendCodeAsync(db, email, user, account, EmailCodePurpose.Verify, now, logger, cancellationToken);
            }

            return ApiResults.Error(StatusCodes.Status403Forbidden, "email_not_verified", "Confirme seu e-mail com o código que enviamos.");
        }

        user.LastLoginAtUtc = now;
        return await AuthEndpoints.IssueSessionAsync(db, user, now, configuration, cancellationToken);
    }

    private static async Task<IResult> ForgotAsync(
        EmailCodeRequest request,
        AppDbContext db,
        IEmailSender email,
        TimeProvider time,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (!email.IsAvailable)
        {
            return EmailUnavailable();
        }

        if (await FindAsync(db, request.Login, cancellationToken) is ({ } user, { } account))
        {
            ApplyLanguage(account, request.Language);
            await SendCodeAsync(db, email, user, account, EmailCodePurpose.Reset, time.GetUtcNow(), loggerFactory.CreateLogger("Auth"), cancellationToken);
        }

        return Results.Accepted();
    }

    private static async Task<IResult> ResetAsync(
        PasswordResetRequest request,
        AppDbContext db,
        TimeProvider time,
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        // A senha nova é conferida antes do código, para um erro de digitação não gastar uma tentativa.
        if (!EmailAccountRules.IsValidPassword(request.NewPassword))
        {
            return InvalidPassword();
        }

        var now = time.GetUtcNow();
        if (!EmailAccountRules.IsValidCode(request.Code) ||
            await FindAsync(db, request.Login, cancellationToken) is not ({ } user, { } account) ||
            !await CheckCodeAsync(db, user.Id, EmailCodePurpose.Reset, request.Code, now, cancellationToken))
        {
            return InvalidCode();
        }

        account.PasswordHash = PasswordHasher.Hash(request.NewPassword);
        account.VerifiedAtUtc ??= now; // o código chegou ao e-mail: ele está confirmado
        account.FailedLogins = 0;
        account.LockedUntilUtc = null;
        user.LastLoginAtUtc = now;

        // Quem sabia a senha antiga perde o acesso.
        await db.Sessions.Where(s => s.UserId == user.Id).ExecuteDeleteAsync(cancellationToken);
        await db.EmailCodes.Where(c => c.UserId == user.Id).ExecuteDeleteAsync(cancellationToken);
        loggerFactory.CreateLogger("Auth").LogInformation("Senha da conta {UserId} trocada pela recuperação.", user.Id);
        return await AuthEndpoints.IssueSessionAsync(db, user, now, configuration, cancellationToken);
    }

    /// <summary>Conta com e-mail pelo e-mail ou pelo nome de usuário (com ou sem o @ na frente).</summary>
    private static async Task<(User User, EmailAccount Account)?> FindAsync(AppDbContext db, string? login, CancellationToken cancellationToken)
    {
        var value = (login ?? "").Trim();
        EmailAccount? account = null;
        if (value.IndexOf('@') > 0 && EmailAccountRules.NormalizeEmail(value) is { } address)
        {
            account = await db.EmailAccounts.FirstOrDefaultAsync(a => a.Email == address, cancellationToken);
        }
        else if (EmailAccountRules.NormalizeUsername(value) is { } username)
        {
            account = await db.EmailAccounts.FirstOrDefaultAsync(a => a.Username == username, cancellationToken);
        }

        if (account is null)
        {
            return null;
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == account.UserId, cancellationToken);
        return user is null ? null : (user, account);
    }

    private static void ApplyLanguage(EmailAccount account, string? language)
    {
        if (language is not null && EmailAccountRules.Languages.Contains(language))
        {
            account.Language = language;
        }
    }

    /// <summary>
    /// Troca o código pendente da finalidade por um novo e o envia. Com <paramref name="throttle"/>, não envia de novo se
    /// o último saiu há menos de <see cref="ResendInterval"/>. Falha no envio só vai para o log: a pessoa pede outro.
    /// </summary>
    private static async Task SendCodeAsync(
        AppDbContext db,
        IEmailSender sender,
        User user,
        EmailAccount account,
        EmailCodePurpose purpose,
        DateTimeOffset now,
        ILogger logger,
        CancellationToken cancellationToken,
        bool throttle = true)
    {
        var existing = await db.EmailCodes.Where(c => c.UserId == user.Id && c.Purpose == purpose).ToListAsync(cancellationToken);
        if (throttle && existing.Any(c => c.CreatedAtUtc > now - ResendInterval))
        {
            return;
        }

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        db.EmailCodes.RemoveRange(existing);
        db.EmailCodes.Add(new EmailCode
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Purpose = purpose,
            CodeHash = HashCode(user.Id, purpose, code),
            CreatedAtUtc = now,
            ExpiresAtUtc = now + CodeLifetime,
        });
        await db.SaveChangesAsync(cancellationToken);

        var name = user.GlobalName ?? user.Username;
        var message = purpose == EmailCodePurpose.Verify
            ? EmailTemplates.VerifyCode(account.Email, name, code, account.Language)
            : EmailTemplates.ResetCode(account.Email, name, code, account.Language);
        try
        {
            await sender.SendAsync(message, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Nem o código nem o e-mail vão para o log.
            logger.LogWarning("Falha ao enviar o código {Purpose} da conta {UserId} ({ExceptionType}).", purpose, user.Id, ex.GetType().Name);
        }
    }

    /// <summary>Confere o código e o consome. Cada erro gasta uma tentativa; esgotadas, ou vencido, o código deixa de valer.</summary>
    private static async Task<bool> CheckCodeAsync(
        AppDbContext db, Guid userId, EmailCodePurpose purpose, string code, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stored = await db.EmailCodes.FirstOrDefaultAsync(c => c.UserId == userId && c.Purpose == purpose, cancellationToken);
        if (stored is null)
        {
            return false;
        }

        if (stored.ExpiresAtUtc <= now)
        {
            db.EmailCodes.Remove(stored);
            await db.SaveChangesAsync(cancellationToken);
            return false;
        }

        var matches = CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(HashCode(userId, purpose, code)),
            Encoding.ASCII.GetBytes(stored.CodeHash));
        if (matches || ++stored.Attempts >= MaxCodeAttempts)
        {
            db.EmailCodes.Remove(stored);
        }

        await db.SaveChangesAsync(cancellationToken);
        return matches;
    }

    private static string HashCode(Guid userId, EmailCodePurpose purpose, string code) =>
        SessionTokens.Hash($"{userId:N}:{purpose}:{code}");

    private static IResult InvalidCredentials() =>
        ApiResults.Error(StatusCodes.Status401Unauthorized, "invalid_credentials", "E-mail, nome de usuário ou senha incorretos.");

    private static IResult InvalidCode() =>
        ApiResults.Error(StatusCodes.Status400BadRequest, "invalid_code", "Código incorreto ou vencido. Peça outro.");

    private static IResult InvalidPassword() =>
        ApiResults.Error(StatusCodes.Status400BadRequest, "invalid_password",
            $"A senha precisa ter de {EmailAccountRules.MinPasswordLength} a {EmailAccountRules.MaxPasswordLength} caracteres.");

    private static IResult EmailUnavailable() =>
        ApiResults.Error(StatusCodes.Status503ServiceUnavailable, "email_unavailable", "O envio de e-mails não está disponível agora. Tente mais tarde.");
}
