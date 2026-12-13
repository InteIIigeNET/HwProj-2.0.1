using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace HwProj.Models.SolutionsService
{
    public static class SolutionCommentUtils
    {
        public static string WithoutCriterionScores(string comment, bool keepCriterionNames = false)
        {
            if (string.IsNullOrEmpty(comment)) return comment;
            var lines = comment.Split('\n');
            var result = new List<string>();
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Trim() != "| Критерий оценивания | Баллы |")
                {
                    result.Add(lines[i]);
                    continue;
                }

                var headerAdded = false;
                while (i + 1 < lines.Length)
                {
                    var row = lines[i + 1].Trim();
                    if (!row.StartsWith("|") || !row.EndsWith("|")) break;
                    i++;
                    if (!keepCriterionNames || row.Length < 3) continue;

                    // Последняя ячейка содержит оценку. В самом названии может быть символ «|».
                    var separator = row.LastIndexOf('|', row.Length - 2);
                    if (separator <= 0) continue;
                    var name = row.Substring(1, separator - 1).Trim();
                    if (name == "---" || name == "Доп. оценка" || name.Length == 0) continue;
                    name = Regex.Replace(name, @" \(сдано (?:вовремя|позже(?: на [^()]*)?)\)$", "");
                    if (!headerAdded)
                    {
                        result.Add("| Критерий оценивания |");
                        result.Add("| --- |");
                        headerAdded = true;
                    }
                    result.Add("| " + name.Replace("|", @"\|") + " |");
                }
            }
            return string.Join("\n", result).Trim();
        }
    }
}
