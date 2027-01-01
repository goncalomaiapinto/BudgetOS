using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Api.Import;

/// <param name="Amount">Positive = payment; negative = refund.</param>
/// <param name="Hash">Identifies the line across re-imports (includes its occurrence number, see <see cref="ApplePayParser"/>).</param>
public record ApplePayLine(int LineNumber, string Raw, DateTime When, string Merchant, decimal Amount, string Card, string Hash);

public record ParseError(int LineNumber, string Raw, string Message, string Hash);

/// <summary>
/// Reads the Apple Pay export: one payment per line, <c>yyyy-MM-dd HH:mm:ss;merchant;amount;card</c>.
/// Amounts may carry € / EUR and use a decimal comma ("12,50 €", "€1.234,56"). Bad lines become errors, never exceptions.
/// </summary>
public static partial class ApplePayParser
{
    public const string DateFormat = "yyyy-MM-dd HH:mm:ss";

    public static (List<ApplePayLine> Lines, List<ParseError> Errors) Parse(IEnumerable<string> lines)
    {
        var parsed = new List<ApplePayLine>();
        var errors = new List<ParseError>();
        // Two identical payments (two coffees in the same minute) are both real: the n-th copy gets its own hash.
        var seen = new Dictionary<string, int>();
        string Occurrence(string key) => $"{key}|{(seen[key] = seen.GetValueOrDefault(key) + 1)}";

        var number = 0;
        foreach (var rawLine in lines)
        {
            number++;
            var raw = rawLine.Trim().TrimStart('﻿');
            if (raw.Length == 0) continue;

            var parts = raw.Split(';');
            var fields = parts.Select(f => f.Trim()).ToArray();
            if (number == 1 && fields[0].StartsWith("data", StringComparison.OrdinalIgnoreCase)) continue; // header

            var error = Read(fields, parts, out var when, out var merchant, out var amount, out var card);
            if (error is not null)
            {
                errors.Add(new ParseError(number, raw, error, Hash(Occurrence($"invalid|{raw}"))));
                continue;
            }
            var key = string.Join('|', when.ToString(DateFormat, CultureInfo.InvariantCulture), merchant.ToUpperInvariant(),
                amount.ToString("F2", CultureInfo.InvariantCulture), card.ToUpperInvariant());
            parsed.Add(new ApplePayLine(number, raw, when, merchant, amount, card, Hash(Occurrence(key))));
        }
        return (parsed, errors);
    }

    private static string? Read(string[] f, string[] untrimmed, out DateTime when, out string merchant, out decimal amount, out string card)
    {
        when = default; merchant = ""; amount = 0; card = "";
        if (f.Length < 4) return $"Esperava 4 campos (data;comerciante;valor;cartão) e a linha tem {f.Length}.";

        // A ';' inside the merchant name splits it: everything between the date and the last two fields is the merchant.
        merchant = string.Join(';', untrimmed[1..^2]).Trim();
        card = f[^1];
        if (!DateTime.TryParseExact(f[0], DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out when))
            return $"Data inválida \"{f[0]}\" (esperado {DateFormat}).";
        if (merchant.Length == 0) return "Falta o comerciante.";
        if (merchant.Length > 480) return "O nome do comerciante é demasiado longo.";
        return ParseAmount(f[^2], out amount);
    }

    /// <summary>"12,50", "-3,20 €", "€1.234,56", "EUR 7.5", "1,234.56". Only euros: other currencies are an error.</summary>
    public static string? ParseAmount(string text, out decimal amount)
    {
        amount = 0;
        var s = text.Replace(' ', ' ').Replace(' ', ' ').Replace(" ", "");
        var negative = s.Contains('-') || s.Contains('−');
        s = s.Replace("-", "").Replace("−", "").Replace("+", "");

        var currency = CurrencyPart().Match(s);
        if (currency.Success)
        {
            var code = currency.Value;
            if (code != "€" && !code.Equals("EUR", StringComparison.OrdinalIgnoreCase))
                return $"Moeda não suportada \"{code}\": só euros (o extrato do banco traz depois o valor em euros).";
            s = CurrencyPart().Replace(s, "");
        }
        if (!NumberPart().IsMatch(s)) return $"Valor inválido \"{text}\".";

        // The last separator followed by 1-2 digits is the decimal one; everything else groups thousands.
        var last = s.LastIndexOfAny([',', '.']);
        var decimals = last >= 0 && s.Length - last - 1 is 1 or 2;
        var digits = decimals ? s[..last].Replace(",", "").Replace(".", "") + "." + s[(last + 1)..] : s.Replace(",", "").Replace(".", "");
        if (!decimal.TryParse(digits, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount))
            return $"Valor inválido \"{text}\".";
        if (amount == 0) return "O valor é zero.";
        if (amount >= 10_000_000_000m) return "O valor é demasiado grande.";
        if (negative) amount = -amount;
        return null;
    }

    public static string Hash(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    [GeneratedRegex(@"[^\d.,]+")]
    private static partial Regex CurrencyPart();

    [GeneratedRegex(@"^\d[\d.,]*$")]
    private static partial Regex NumberPart();
}
