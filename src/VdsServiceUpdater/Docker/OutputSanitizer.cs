using System.Text.RegularExpressions;

namespace VdsServiceUpdater.Docker;

/// <summary>Подготовка вывода docker для логов и ответа: маскировка секретов и хвост ограниченной длины.</summary>
public static class OutputSanitizer
{
    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    // Имя (в том числе с приставкой: POSTGRES_PASSWORD), необязательная кавычка (JSON), ':' или '=', значение.
    // Значение: в экранированных кавычках (JSON внутри JSON), в кавычках, либо до пробела с необязательной схемой (Bearer ...).
    private static readonly Regex SecretPattern = new(
        """(?<name>(?:password|passwd|pwd|token|secret|authorization)(?:\\?["'])?\s*[:=]\s*)""" +
        """(?:\\"[^"\r\n]*"?|"(?:[^"\\\r\n]|\\.|"")*"?|'(?:[^'\r\n]|'')*'?|(?:(?:bearer|basic|digest|token)[ \t]+)?\S+)""",
        Opts, RegexTimeout);

    // scheme://user:password@host
    private static readonly Regex UrlPassword = new(@"://(?<user>[^\s/:@]*):[^\s/]+@", Opts, RegexTimeout);

    public static string Mask(string text, IEnumerable<string?> secrets)
    {
        foreach (var s in secrets)
            if (!string.IsNullOrEmpty(s)) text = text.Replace(s, "***", StringComparison.Ordinal);
        try { return UrlPassword.Replace(SecretPattern.Replace(text, "${name}***"), "://${user}:***@"); }
        catch (RegexMatchTimeoutException) { return "[output hidden: secrets could not be masked in time]"; }
    }

    public static string Tail(string text, int max) =>
        text.Length <= max ? text : "…" + text[^max..];

    public static string Prepare(string text, IEnumerable<string?> secrets, int max = 1500) =>
        Tail(Mask(text, secrets).Trim(), max);
}
