using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace RK84Lighting.App.Controls;

/// <summary>
/// Lightweight native WPF Markdown renderer for GitHub Release notes.
/// Supports headings (## / ###), bullet lists, bold (**text**), and inline code (`code`)
/// while respecting Windows 11 Light, Dark, and High Contrast theme brushes with zero WebView overhead.
/// </summary>
public static partial class MarkdownNotesRenderer
{
    public static void Populate(Panel container, string? markdown)
    {
        container.Children.Clear();
        if (string.IsNullOrWhiteSpace(markdown))
        {
            container.Children.Add(new TextBlock
            {
                Text = "No release notes were provided for this version.",
                FontSize = 13,
                Opacity = 0.72,
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var isFirstBlock = true;

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                var heading = new TextBlock
                {
                    Text = trimmed[4..].Trim(),
                    FontSize = 13.5,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, isFirstBlock ? 0 : 12, 0, 4),
                    TextWrapping = TextWrapping.Wrap
                };
                container.Children.Add(heading);
                isFirstBlock = false;
                continue;
            }

            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                var heading = new TextBlock
                {
                    Text = trimmed[3..].Trim(),
                    FontSize = 15,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, isFirstBlock ? 0 : 14, 0, 6),
                    TextWrapping = TextWrapping.Wrap
                };
                container.Children.Add(heading);
                isFirstBlock = false;
                continue;
            }

            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                var heading = new TextBlock
                {
                    Text = trimmed[2..].Trim(),
                    FontSize = 16,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, isFirstBlock ? 0 : 14, 0, 6),
                    TextWrapping = TextWrapping.Wrap
                };
                container.Children.Add(heading);
                isFirstBlock = false;
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                var indentSpaces = line.Length - trimmed.Length;
                var extraIndent = Math.Min(24, (indentSpaces / 2) * 12);

                var row = new Grid
                {
                    Margin = new Thickness(extraIndent, 2, 0, 4)
                };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var bullet = new TextBlock
                {
                    Text = "•",
                    FontSize = 13,
                    Opacity = 0.72,
                    VerticalAlignment = VerticalAlignment.Top
                };
                Grid.SetColumn(bullet, 0);

                var body = CreateFormattedTextBlock(trimmed[2..].Trim());
                Grid.SetColumn(body, 1);

                row.Children.Add(bullet);
                row.Children.Add(body);
                container.Children.Add(row);
                isFirstBlock = false;
                continue;
            }

            var paragraph = CreateFormattedTextBlock(trimmed);
            paragraph.Margin = new Thickness(0, isFirstBlock ? 0 : 4, 0, 4);
            container.Children.Add(paragraph);
            isFirstBlock = false;
        }
    }

    private static TextBlock CreateFormattedTextBlock(string text)
    {
        var tb = new TextBlock
        {
            FontSize = 12.5,
            LineHeight = 19,
            Opacity = 0.88,
            TextWrapping = TextWrapping.Wrap
        };

        var idx = 0;
        foreach (Match match in InlineTokenRegex().Matches(text))
        {
            if (match.Index > idx)
                tb.Inlines.Add(new Run(text[idx..match.Index]));

            if (match.Groups["bold"].Success)
            {
                tb.Inlines.Add(new Run(match.Groups["bold"].Value) { FontWeight = FontWeights.SemiBold });
            }
            else if (match.Groups["code"].Success)
            {
                var codeRun = new Run(match.Groups["code"].Value)
                {
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12
                };
                tb.Inlines.Add(codeRun);
            }
            else if (match.Groups["linktext"].Success)
            {
                tb.Inlines.Add(new Run(match.Groups["linktext"].Value) { FontWeight = FontWeights.Medium });
            }

            idx = match.Index + match.Length;
        }

        if (idx < text.Length)
            tb.Inlines.Add(new Run(text[idx..]));

        return tb;
    }

    [GeneratedRegex(@"\*\*(?<bold>[^*]+)\*\*|`(?<code>[^`]+)`|\[(?<linktext>[^\]]+)\]\([^)]+\)")]
    private static partial Regex InlineTokenRegex();
}
