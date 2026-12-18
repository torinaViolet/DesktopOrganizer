using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopOrganizer.Core;

internal static class PinyinSearch
{
    private const uint CodePageGbk = 936;
    private static readonly ConcurrentDictionary<string, string> InitialsCache = new(StringComparer.Ordinal);
    private static readonly (int MinCode, char Letter)[] Gb2312Bounds =
    [
        (0xB0A1, 'a'), (0xB0C5, 'b'), (0xB2C1, 'c'), (0xB4EE, 'd'),
        (0xB6EA, 'e'), (0xB7A2, 'f'), (0xB8C1, 'g'), (0xB9FE, 'h'),
        (0xBBF7, 'j'), (0xBFA6, 'k'), (0xC0AC, 'l'), (0xC2E8, 'm'),
        (0xC4C3, 'n'), (0xC5B6, 'o'), (0xC5BE, 'p'), (0xC6DA, 'q'),
        (0xC8BB, 'r'), (0xC8F6, 's'), (0xCBFA, 't'), (0xCDDA, 'w'),
        (0xCEF4, 'x'), (0xD1B9, 'y'), (0xD4D1, 'z')
    ];

    private static readonly Dictionary<char, char> ExtraChars = new()
    {
        ['哔'] = 'b', ['哩'] = 'l', ['喵'] = 'm', ['哒'] = 'd', ['咚'] = 'd',
        ['嘟'] = 'd', ['咪'] = 'm', ['咔'] = 'k', ['嗨'] = 'h', ['呗'] = 'b',
        ['咻'] = 'x', ['魅'] = 'm', ['麒'] = 'q', ['麟'] = 'l', ['鸿'] = 'h',
        ['濛'] = 'm', ['沐'] = 'm', ['岚'] = 'l', ['弈'] = 'y', ['奕'] = 'y',
        ['骁'] = 'x', ['萤'] = 'y', ['睿'] = 'r', ['昕'] = 'x', ['晖'] = 'h',
        ['皓'] = 'h', ['琪'] = 'q', ['璇'] = 'x', ['茗'] = 'm', ['芙'] = 'f',
        ['芷'] = 'z', ['倩'] = 'q', ['炫'] = 'x', ['焱'] = 'y', ['淼'] = 'm',
        ['鑫'] = 'x', ['吒'] = 'z', ['珈'] = 'j', ['瑜'] = 'y', ['瑾'] = 'j',
        ['曜'] = 'y', ['呱'] = 'g', ['喔'] = 'o', ['嗒'] = 'd', ['讯'] = 'x',
        ['腾'] = 't', ['酷'] = 'k', ['迅'] = 'x', ['夸'] = 'k', ['抖'] = 'd',
        ['剪'] = 'j', ['映'] = 'y', ['钉'] = 'd', ['飞'] = 'f', ['书'] = 's',
        ['微'] = 'w', ['信'] = 'x', ['网'] = 'w', ['易'] = 'y', ['云'] = 'y',
        ['音'] = 'y', ['雷'] = 'l', ['电'] = 'd', ['脑'] = 'n',
        ['管'] = 'g', ['家'] = 'j', ['百'] = 'b', ['度'] = 'd', ['盘'] = 'p',
        ['淘'] = 't', ['宝'] = 'b', ['京'] = 'j', ['东'] = 'd', ['知'] = 'z',
        ['乎'] = 'h', ['豆'] = 'd', ['包'] = 'b', ['元'] = 'y', ['星'] = 'x',
        ['穹'] = 'q', ['铁'] = 't', ['道'] = 'd', ['原'] = 'y', ['神'] = 's',
        ['鸣'] = 'm', ['潮'] = 'c', ['绝'] = 'j', ['区'] = 'q', ['零'] = 'l',
        ['崩'] = 'b', ['坏'] = 'h', ['重'] = 'c', ['庆'] = 'q', ['长'] = 'c',
        ['乐'] = 'l', ['藏'] = 'c', ['调'] = 't', ['查'] = 'c', ['行'] = 'x'
    };

    internal sealed class Query(string text)
    {
        private readonly (string Text, string? Initials)[] _tokens = text
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(token => (token, IsAsciiAlphaNum(token) ? token.ToLowerInvariant() : null)).ToArray();

        public bool Matches(string name, string? original = null, string? executable = null)
        {
            foreach (var (token, initials) in _tokens)
            {
                if (!Contains(name, token, initials) && !Contains(original, token, initials) && !Contains(executable, token, initials))
                    return false;
            }
            return true;
        }

        // Each token may come from a different field (for example an alias and exe).
        public int Score(string name, string? original, string? executable)
        {
            var total = 0;
            foreach (var (token, initials) in _tokens)
            {
                var score = Math.Max(Rank(name, token, initials),
                    Math.Max(Rank(original, token, initials) - 1, Rank(executable, token, initials) - 2));
                if (score <= 0) return 0;
                total += score;
            }
            return total;
        }

        private static int Rank(string? field, string token, string? initials)
        {
            if (string.IsNullOrEmpty(field)) return 0;
            if (field.Equals(token, StringComparison.OrdinalIgnoreCase)) return 100;
            if (field.StartsWith(token, StringComparison.OrdinalIgnoreCase)) return 80;
            var acronym = initials is null ? null : GetInitials(field);
            if (acronym is not null && acronym == initials) return 90;
            if (field.Contains(token, StringComparison.OrdinalIgnoreCase)) return 65;
            if (acronym is null || initials is null) return 0;
            if (acronym.StartsWith(initials, StringComparison.Ordinal)) return 50;
            return acronym.Contains(initials, StringComparison.Ordinal) ? 40 : 0;
        }

        private static bool Contains(string? field, string token, string? initials) => !string.IsNullOrEmpty(field)
            && (field.Contains(token, StringComparison.OrdinalIgnoreCase)
                || (initials is not null && GetInitials(field).Contains(initials, StringComparison.Ordinal)));
    }

    public static string GetInitials(string text) =>
        InitialsCache.GetOrAdd(text, BuildInitials);

    private static string BuildInitials(string text)
    {
        var sb = new StringBuilder(text.Length);
        var prevWasLetter = false;
        var prevWasLower = false;

        for (var index = 0; index < text.Length; index++)
        {
            var ch = text[index];
            if (ch is >= 'a' and <= 'z')
            {
                if (!prevWasLetter)
                    sb.Append(ch);
                prevWasLetter = true;
                prevWasLower = true;
            }
            else if (ch is >= 'A' and <= 'Z')
            {
                if (!prevWasLetter || prevWasLower)
                    sb.Append(char.ToLowerInvariant(ch));
                prevWasLetter = true;
                prevWasLower = false;
            }
            else if (ch is >= '0' and <= '9')
            {
                sb.Append(ch);
                prevWasLetter = false;
                prevWasLower = false;
            }
            else if (ch >= 0x4E00 && ch <= 0x9FFF)
            {
                var letter = ch == '乐' && index > 0 && text[index - 1] is '音' or '声' or '器' or '民' or '歌'
                    ? 'y' : GetHanziInitial(ch);
                if (letter != '\0')
                    sb.Append(letter);
                prevWasLetter = false;
                prevWasLower = false;
            }
            else
            {
                prevWasLetter = false;
                prevWasLower = false;
            }
        }
        return sb.ToString();
    }

    private static char GetHanziInitial(char ch)
    {
        if (ExtraChars.TryGetValue(ch, out var mapped))
            return mapped;

        var bytes = new byte[4];
        var written = WideCharToMultiByte(CodePageGbk, 0, ref ch, 1, bytes, bytes.Length, IntPtr.Zero, IntPtr.Zero);
        if (written != 2)
            return '\0';

        var code = (bytes[0] << 8) | bytes[1];
        if (code < 0xB0A1 || code > 0xD7F9)
            return '\0';

        for (var i = Gb2312Bounds.Length - 1; i >= 0; i--)
        {
            if (code >= Gb2312Bounds[i].MinCode)
                return Gb2312Bounds[i].Letter;
        }
        return '\0';
    }

    private static bool IsAsciiAlphaNum(string value)
    {
        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterOrDigit(ch))
                return false;
        }
        return value.Length > 0;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int WideCharToMultiByte(
        uint codePage, uint flags, ref char wideCharStr, int wideCharCount,
        byte[] multiByteStr, int multiByteCount, IntPtr defaultChar, IntPtr usedDefaultChar);
}
