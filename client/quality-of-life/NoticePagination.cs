#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

namespace LocalEdition.PlayerActions
{
    // N47: 本地登录/系统多公告翻页状态机与外服/外部地址拦截守卫（服务端与客户端共用）。
    public static class NoticeUrlGuard
    {
        private static readonly string[] ForbiddenTokens =
        {
            "http://",
            "https://",
            "ftp://",
            "ftps://",
            "file://",
            "ws://",
            "wss://",
            "javascript:",
            "data:",
            "//",
            "www.",
            "<a ",
            "<a>",
            "<a\t",
            "<a\n",
            "<img",
            "<iframe",
            "<script"
        };

        private static readonly string[] ForbiddenHostTlds =
        {
            ".com",
            ".cn",
            ".net",
            ".org",
            ".io",
            ".top",
            ".vip",
            ".xyz",
            ".cc",
            ".tv",
            ".gg",
            ".info",
            ".biz",
            ".app",
            ".dev",
            ".me"
        };

        // 钩入 LegacyLoginAnnouncementContent.ValidHTTPS：本地公告严禁打开或下载任何外部 URL。
        public static bool IsAllowedExternalLink(string? value)
        {
            return false;
        }

        public static bool ContainsExternalUrl(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return false;

            for (int i = 0; i < ForbiddenTokens.Length; i++)
            {
                if (value!.IndexOf(ForbiddenTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            if (ContainsBareIpv4Endpoint(value!))
                return true;

            if (ContainsExternalDomain(value!))
                return true;

            return false;
        }

        private static bool ContainsBareIpv4Endpoint(string text)
        {
            int len = text.Length;
            for (int i = 0; i < len; i++)
            {
                if (!IsAsciiDigit(text[i]))
                    continue;
                if (i > 0 && (IsAsciiAlphaNum(text[i - 1]) || text[i - 1] == '.'))
                    continue;

                int pos = i;
                bool matched = true;
                for (int octet = 0; octet < 4; octet++)
                {
                    if (octet > 0)
                    {
                        if (pos >= len || text[pos] != '.')
                        {
                            matched = false;
                            break;
                        }
                        pos++;
                    }
                    int start = pos;
                    int val = 0;
                    while (pos < len && IsAsciiDigit(text[pos]) && pos - start < 3)
                    {
                        val = val * 10 + (text[pos] - '0');
                        pos++;
                    }
                    if (pos == start || val > 255 || (pos < len && IsAsciiDigit(text[pos])))
                    {
                        matched = false;
                        break;
                    }
                }

                if (!matched)
                    continue;

                // 任意 IPv4 地址（特别是带端口/路径的裸外服 IP 地址）一律拦截。
                if (pos == len || text[pos] == ':' || text[pos] == '/' || char.IsWhiteSpace(text[pos]) ||
                    text[pos] == '"' || text[pos] == '\'' || text[pos] == ')' || text[pos] == ']' ||
                    text[pos] == ',' || text[pos] == '，' || text[pos] == '。')
                {
                    return true;
                }
            }
            return false;
        }

        private static bool ContainsExternalDomain(string text)
        {
            int len = text.Length;
            for (int t = 0; t < ForbiddenHostTlds.Length; t++)
            {
                string tld = ForbiddenHostTlds[t];
                int idx = 0;
                while ((idx = text.IndexOf(tld, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    int after = idx + tld.Length;
                    bool boundaryAfter = after == len || (!IsAsciiAlphaNum(text[after]) && text[after] != '_');
                    if (boundaryAfter && idx > 0 && IsAsciiHostChar(text[idx - 1]))
                    {
                        // 回溯确认域名前缀含至少一个 ASCII 字母（排除纯数字如 1.2），防止误伤普通文本。
                        int p = idx - 1;
                        bool hasLetter = false;
                        while (p >= 0 && (IsAsciiHostChar(text[p]) || text[p] == '.'))
                        {
                            if (IsAsciiLetter(text[p]))
                                hasLetter = true;
                            p--;
                        }
                        if (hasLetter)
                            return true;
                    }
                    idx += tld.Length;
                }
            }
            return false;
        }

        private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';
        private static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        private static bool IsAsciiAlphaNum(char c) => IsAsciiDigit(c) || IsAsciiLetter(c);
        private static bool IsAsciiHostChar(char c) => IsAsciiAlphaNum(c) || c == '-';
    }

    public sealed class NoticeSectionData
    {
        public string Id { get; }
        public string Title { get; }
        public string RichText { get; }
        public bool Enabled { get; }
        public int SortOrder { get; }
        public bool ExpandedByDefault { get; }

        public NoticeSectionData(string id, string title, string richText, bool enabled, int sortOrder, bool expandedByDefault)
        {
            Id = id ?? string.Empty;
            Title = title ?? string.Empty;
            RichText = richText ?? string.Empty;
            Enabled = enabled;
            SortOrder = sortOrder;
            ExpandedByDefault = expandedByDefault;
        }
    }

    public sealed class NoticePageData
    {
        public string Id { get; }
        public string Title { get; }
        public NoticeSectionData[] Sections { get; }

        public NoticePageData(string id, string title, NoticeSectionData[]? sections)
        {
            Id = id ?? string.Empty;
            Title = string.IsNullOrWhiteSpace(title) ? "系统公告" : title.Trim();
            Sections = sections ?? Array.Empty<NoticeSectionData>();
        }
    }

    public sealed class NoticePager
    {
        private readonly NoticePageData[] _pages;
        private int _currentIndex;

        public NoticePager(NoticePageData[]? pages)
        {
            _pages = pages ?? Array.Empty<NoticePageData>();
            _currentIndex = 0;
        }

        public int PageCount => _pages.Length;
        public int CurrentIndex => _currentIndex;
        public int CurrentPageNumber => _pages.Length > 0 ? _currentIndex + 1 : 0;
        public bool ShowControls => _pages.Length > 1;
        public bool ShowPrev => _pages.Length > 1 && _currentIndex > 0;
        public bool ShowNext => _pages.Length > 1 && _currentIndex + 1 < _pages.Length;
        public NoticePageData? CurrentPage => _pages.Length > 0 ? _pages[_currentIndex] : null;

        public string FormatTitle()
        {
            NoticePageData? page = CurrentPage;
            string baseTitle = page != null && !string.IsNullOrWhiteSpace(page.Title) ? page.Title : "系统公告";
            if (!ShowControls)
                return baseTitle;
            return string.Format(CultureInfo.InvariantCulture, "{0} ({1}/{2})", baseTitle, CurrentPageNumber, PageCount);
        }

        public bool TryMovePrev()
        {
            if (!ShowPrev)
                return false;
            _currentIndex--;
            return true;
        }

        public bool TryMoveNext()
        {
            if (!ShowNext)
                return false;
            _currentIndex++;
            return true;
        }

        public bool TryGoTo(int index)
        {
            if (index < 0 || index >= _pages.Length || index == _currentIndex)
                return false;
            _currentIndex = index;
            return true;
        }

        public static bool ValidateLocalPages(IReadOnlyList<NoticePageData>? pages)
        {
            if (pages == null)
                return true;
            for (int i = 0; i < pages.Count; i++)
            {
                NoticePageData page = pages[i];
                if (page == null)
                    return false;
                if (NoticeUrlGuard.ContainsExternalUrl(page.Id) || NoticeUrlGuard.ContainsExternalUrl(page.Title))
                    return false;
                for (int j = 0; j < page.Sections.Length; j++)
                {
                    NoticeSectionData sec = page.Sections[j];
                    if (sec == null)
                        return false;
                    if (NoticeUrlGuard.ContainsExternalUrl(sec.Id) ||
                        NoticeUrlGuard.ContainsExternalUrl(sec.Title) ||
                        NoticeUrlGuard.ContainsExternalUrl(sec.RichText))
                    {
                        return false;
                    }
                }
            }
            return true;
        }
    }
}
