namespace Glacier.Graphics.Text;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

/// <summary>
/// Resolves PostScript / Adobe Glyph List (AGL) glyph names, ligatures, and
/// <c>uniXXXX</c> / <c>uXXXXX</c> identifiers into Unicode strings.
/// </summary>
public static class AdobeGlyphList
{
    private static readonly Dictionary<string, string> NamedGlyphs = new(StringComparer.Ordinal)
    {
        ["space"] = " ",
        ["nbspace"] = "\u00A0",
        ["nonbreakingspace"] = "\u00A0",
        ["exclam"] = "!",
        ["quotedbl"] = "\"",
        ["numbersign"] = "#",
        ["dollar"] = "$",
        ["percent"] = "%",
        ["ampersand"] = "&",
        ["quotesingle"] = "'",
        ["parenleft"] = "(",
        ["parenright"] = ")",
        ["asterisk"] = "*",
        ["plus"] = "+",
        ["comma"] = ",",
        ["hyphen"] = "-",
        ["minus"] = "-",
        ["sfthyphen"] = "-",
        ["period"] = ".",
        ["slash"] = "/",
        ["zero"] = "0",
        ["one"] = "1",
        ["two"] = "2",
        ["three"] = "3",
        ["four"] = "4",
        ["five"] = "5",
        ["six"] = "6",
        ["seven"] = "7",
        ["eight"] = "8",
        ["nine"] = "9",
        ["colon"] = ":",
        ["semicolon"] = ";",
        ["less"] = "<",
        ["equal"] = "=",
        ["greater"] = ">",
        ["question"] = "?",
        ["at"] = "@",
        ["bracketleft"] = "[",
        ["backslash"] = "\\",
        ["bracketright"] = "]",
        ["asciicircum"] = "^",
        ["underscore"] = "_",
        ["grave"] = "`",
        ["braceleft"] = "{",
        ["bar"] = "|",
        ["braceright"] = "}",
        ["asciitilde"] = "~",
        ["exclamdown"] = "¡",
        ["cent"] = "¢",
        ["sterling"] = "£",
        ["currency"] = "¤",
        ["yen"] = "¥",
        ["brokenbar"] = "¦",
        ["section"] = "§",
        ["dieresis"] = "¨",
        ["copyright"] = "©",
        ["ordfeminine"] = "ª",
        ["guillemotleft"] = "«",
        ["logicalnot"] = "¬",
        ["registered"] = "®",
        ["macron"] = "¯",
        ["degree"] = "°",
        ["plusminus"] = "±",
        ["twosuperior"] = "²",
        ["threesuperior"] = "³",
        ["acute"] = "´",
        ["mu"] = "µ",
        ["paragraph"] = "¶",
        ["periodcentered"] = "·",
        ["cedilla"] = "¸",
        ["onesuperior"] = "¹",
        ["ordmasculine"] = "º",
        ["guillemotright"] = "»",
        ["onequarter"] = "¼",
        ["onehalf"] = "½",
        ["threequarters"] = "¾",
        ["questiondown"] = "¿",
        ["Agrave"] = "À",
        ["Aacute"] = "Á",
        ["Acircumflex"] = "Â",
        ["Atilde"] = "Ã",
        ["Adieresis"] = "Ä",
        ["Aring"] = "Å",
        ["AE"] = "Æ",
        ["Ccedilla"] = "Ç",
        ["Egrave"] = "È",
        ["Eacute"] = "É",
        ["Ecircumflex"] = "Ê",
        ["Edieresis"] = "Ë",
        ["Igrave"] = "Ì",
        ["Iacute"] = "Í",
        ["Icircumflex"] = "Î",
        ["Idieresis"] = "Ï",
        ["Eth"] = "Ð",
        ["Ntilde"] = "Ñ",
        ["Ograve"] = "Ò",
        ["Oacute"] = "Ó",
        ["Ocircumflex"] = "Ô",
        ["Otilde"] = "Õ",
        ["Odieresis"] = "Ö",
        ["multiply"] = "×",
        ["Oslash"] = "Ø",
        ["Ugrave"] = "Ù",
        ["Uacute"] = "Ú",
        ["Ucircumflex"] = "Û",
        ["Udieresis"] = "Ü",
        ["Yacute"] = "Ý",
        ["Thorn"] = "Þ",
        ["germandbls"] = "ß",
        ["agrave"] = "à",
        ["aacute"] = "á",
        ["acircumflex"] = "â",
        ["atilde"] = "ã",
        ["adieresis"] = "ä",
        ["aring"] = "å",
        ["ae"] = "æ",
        ["ccedilla"] = "ç",
        ["egrave"] = "è",
        ["eacute"] = "é",
        ["ecircumflex"] = "ê",
        ["edieresis"] = "ë",
        ["igrave"] = "ì",
        ["iacute"] = "í",
        ["icircumflex"] = "î",
        ["idieresis"] = "ï",
        ["eth"] = "ð",
        ["ntilde"] = "ñ",
        ["ograve"] = "ò",
        ["oacute"] = "ó",
        ["ocircumflex"] = "ô",
        ["otilde"] = "õ",
        ["odieresis"] = "ö",
        ["divide"] = "÷",
        ["oslash"] = "ø",
        ["ugrave"] = "ù",
        ["uacute"] = "ú",
        ["ucircumflex"] = "û",
        ["udieresis"] = "ü",
        ["yacute"] = "ý",
        ["thorn"] = "þ",
        ["ydieresis"] = "ÿ",
        ["Amacron"] = "Ā",
        ["amacron"] = "ā",
        ["Emacron"] = "Ē",
        ["emacron"] = "ē",
        ["Imacron"] = "Ī",
        ["imacron"] = "ī",
        ["Omacron"] = "Ō",
        ["omacron"] = "ō",
        ["Umacron"] = "Ū",
        ["umacron"] = "ū",
        ["Eng"] = "Ŋ",
        ["eng"] = "ŋ",
        ["OE"] = "Œ",
        ["oe"] = "œ",
        ["Scaron"] = "Š",
        ["scaron"] = "š",
        ["Ydieresis"] = "Ÿ",
        ["Zcaron"] = "Ž",
        ["zcaron"] = "ž",
        ["endash"] = "–",
        ["emdash"] = "—",
        ["quoteleft"] = "‘",
        ["quoteright"] = "’",
        ["quotesinglbase"] = "‚",
        ["quotedblleft"] = "“",
        ["quotedblright"] = "”",
        ["quotedblbase"] = "„",
        ["dagger"] = "†",
        ["daggerdbl"] = "‡",
        ["bullet"] = "•",
        ["ellipsis"] = "…",
        ["perthousand"] = "‰",
        ["guilsinglleft"] = "‹",
        ["guilsinglright"] = "›",
        ["Euro"] = "€",
        ["trademark"] = "™",
        ["fi"] = "fi",
        ["fl"] = "fl",
        ["ff"] = "ff",
        ["ffi"] = "ffi",
        ["ffl"] = "ffl",
        ["dlinebelow"] = "ḏ",
        ["Dlinebelow"] = "Ḏ",
        ["llinebelow"] = "ḻ",
        ["Llinebelow"] = "Ḻ",
        ["nlinebelow"] = "ṉ",
        ["Nlinebelow"] = "Ṉ",
        ["rlinebelow"] = "ṟ",
        ["Rlinebelow"] = "Ṟ",
        ["tlinebelow"] = "ṯ",
        ["Tlinebelow"] = "Ṯ",
    };

    /// <summary>
    /// Resolves a glyph name to Unicode text, or returns <see langword="null"/> if unmapped.
    /// </summary>
    public static string? ResolveGlyphName(string? glyphName) =>
        TryResolve(glyphName, out string unicode) ? unicode : null;

    /// <summary>
    /// Attempts to resolve a PostScript glyph name (such as <c>A</c>, <c>period</c>,
    /// <c>uni0041</c>, or <c>f_i</c>) to Unicode text.
    /// Returns <see langword="false"/> for unmapped, control, or <c>.notdef</c> names.
    /// </summary>
    public static bool TryResolve(string? glyphName, out string unicode)
    {
        unicode = string.Empty;
        if (string.IsNullOrWhiteSpace(glyphName))
        {
            return false;
        }

        string name = glyphName.Trim();
        if (name is ".notdef" or ".null" or "nonmarkingreturn")
        {
            return false;
        }

        int dotIndex = name.IndexOf('.');
        if (dotIndex > 0)
        {
            name = name[..dotIndex];
        }

        if (name.Length == 1 && name[0] >= 0x20 && name[0] <= 0x7E)
        {
            unicode = name;
            return true;
        }

        if (NamedGlyphs.TryGetValue(name, out string? mapped))
        {
            unicode = mapped;
            return true;
        }

        if (name.Contains('_'))
        {
            var sb = new StringBuilder();
            foreach (string part in name.Split('_', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!TryResolve(part, out string partText))
                {
                    return false;
                }
                sb.Append(partText);
            }

            if (sb.Length > 0)
            {
                unicode = sb.ToString();
                return true;
            }
        }

        if (name.StartsWith("uni", StringComparison.Ordinal) && name.Length >= 7 && (name.Length - 3) % 4 == 0)
        {
            var sb = new StringBuilder();
            for (int i = 3; i < name.Length; i += 4)
            {
                if (!int.TryParse(name.AsSpan(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int cp) ||
                    cp is < 0 or > 0x10FFFF || (cp is >= 0xD800 and <= 0xDFFF))
                {
                    return false;
                }
                sb.Append(char.ConvertFromUtf32(cp));
            }

            unicode = sb.ToString();
            return true;
        }

        if (name.Length >= 5 && name.Length <= 7 && name[0] == 'u')
        {
            if (int.TryParse(name.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int cp) &&
                cp is >= 0x20 and <= 0x10FFFF && !(cp is >= 0xD800 and <= 0xDFFF))
            {
                unicode = char.ConvertFromUtf32(cp);
                return true;
            }
        }

        return false;
    }
}
