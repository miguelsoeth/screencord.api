using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ScreenCord.Api.Auth;

/// <summary>
/// Senhas das contas com e-mail: PBKDF2-HMAC-SHA256 com sal aleatório. O formato guarda o algoritmo e as iterações
/// (<c>pbkdf2-sha256$iterações$sal$hash</c>), então dá para subir as iterações depois sem invalidar as senhas antigas
/// (<see cref="NeedsRehash"/>: a senha certa é regravada com o valor novo).
/// </summary>
public static class PasswordHasher
{
    private const string Algorithm = "pbkdf2-sha256";
    private const int SaltSize = 16;
    private const int KeySize = 32;

    /// <summary>Recomendação da OWASP para PBKDF2-HMAC-SHA256.</summary>
    public const int DefaultIterations = 600_000;

    // Hash de uma senha qualquer, para gastar o mesmo tempo quando a conta não existe (não revela se ela existe).
    private static readonly Lazy<string> Dummy = new(() => Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(16))));

    public static string Hash(string password, int iterations = DefaultIterations)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, KeySize);
        return string.Join('$', Algorithm, iterations.ToString(CultureInfo.InvariantCulture), Convert.ToBase64String(salt), Convert.ToBase64String(key));
    }

    public static bool Verify(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != Algorithm ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var iterations) || iterations is < 1 or > 10_000_000)
        {
            return false;
        }

        byte[] salt, expected;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expected = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public static bool NeedsRehash(string stored) =>
        stored.Split('$') is not [Algorithm, var iterations, _, _] || iterations != DefaultIterations.ToString(CultureInfo.InvariantCulture);

    /// <summary>Gasta o tempo de uma verificação sem conta nenhuma.</summary>
    public static void VerifyDummy(string password) => Verify(password, Dummy.Value);
}
