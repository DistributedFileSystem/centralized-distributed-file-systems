using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Dfs.Client.Desktop.ViewModels;

public static class OrganizationSlug
{
    public static string Suggest(string name, IEnumerable<string> existingSlugs)
    {
        var normalized = (name ?? "").ToLowerInvariant().Replace('đ', 'd').Normalize(NormalizationForm.FormD);
        var plain = new string(normalized.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
        var slug = Regex.Replace(plain, "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length > 240) slug = slug[..240].TrimEnd('-');
        if (slug.Length == 0) return "";
        var used = existingSlugs.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = slug;
        for (var suffix = 2; used.Contains(candidate); suffix++) candidate = $"{slug}-{suffix}";
        return candidate;
    }
}
