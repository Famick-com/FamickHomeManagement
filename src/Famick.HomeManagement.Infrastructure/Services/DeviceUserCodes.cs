using System.Security.Cryptography;

namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// The code a member types to approve a device: eight consonants, shown as <c>XXXX-XXXX</c>.
/// </summary>
/// <remarks>
/// RFC 8628 §6.1's alphabet. Leaving out vowels avoids look-alikes (O and 0, I and 1) and keeps
/// codes from spelling words. 20^8 codes, against a few that are live for ten minutes, and typing
/// one in needs a signed-in session.
/// </remarks>
public static class DeviceUserCodes
{
    public const string Alphabet = "BCDFGHJKLMNPQRSTVWXZ";
    public const int Length = 8;

    public static string Generate() =>
        string.Create(Length, 0, static (code, _) =>
        {
            for (var i = 0; i < code.Length; i++)
            {
                code[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
            }
        });

    /// <summary>
    /// The stored form of what someone typed, ignoring case, spaces and hyphens. Null when it
    /// can't be a code.
    /// </summary>
    public static string? Normalize(string? typed)
    {
        if (string.IsNullOrWhiteSpace(typed))
        {
            return null;
        }

        var code = new string(typed.Where(c => c is not (' ' or '-')).Select(char.ToUpperInvariant).ToArray());
        return code.Length == Length && code.All(Alphabet.Contains) ? code : null;
    }

    public static string Format(string code) => $"{code[..4]}-{code[4..]}";
}
