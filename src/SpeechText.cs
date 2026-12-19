using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Tables = Markdig.Extensions.Tables;

namespace SkreetOs
{
    // What the voice says for a message: its words without the Markdown. Code blocks are announced, not read out.
    // Your own prompts, tool calls and command output are never read.
    public static class SpeechText
    {
        const int MaxSource = 100000;   // the same limit MarkdownView parses
        static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
            .DisableHtml().UsePipeTables()
            .UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough)
            .UseAutoLinks().UseTaskLists().Build();
        static readonly Regex Url = new(@"\bhttps?://\S*[^\s.,;:!?)\]}'""]", RegexOptions.IgnoreCase);   // not the punctuation after it
        static readonly Regex Spaces = new(@"[ \t]{2,}");

        public static string For(ChatMessage m) =>
            m == null || m.IsUser || !m.HasText || m.IsShellOutput ? "" : m.Speaker == "SkreetOs" ? Clean(m.Text) : FromMarkdown(m.Text);

        public static string FromMarkdown(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            if (text.Length > MaxSource) text = text.Substring(0, MaxSource);
            var sb = new StringBuilder();
            try { Blocks(Markdown.Parse(text, Pipeline), sb); }
            catch (Exception) { return Clean(text); }   // unparseable (e.g. nested too deeply): read it as written
            return Clean(sb.ToString());
        }

        static void Blocks(ContainerBlock source, StringBuilder sb)
        {
            foreach (var block in source)
                switch (block)
                {
                    case CodeBlock: Sentence("Code block", sb); break;
                    case Tables.Table table:
                        foreach (var row in table.OfType<Tables.TableRow>())
                            Sentence(string.Join(", ", row.OfType<Tables.TableCell>().Select(CellText).Where(t => t != "")), sb);
                        break;
                    case ContainerBlock inner: Blocks(inner, sb); break;
                    case LeafBlock { Inline: not null } leaf:
                        var line = new StringBuilder();
                        Inlines(leaf.Inline, line);
                        Sentence(line.ToString(), sb);
                        break;
                }
        }

        static string CellText(Tables.TableCell cell)
        {
            var sb = new StringBuilder();
            Blocks(cell, sb);
            return sb.ToString().Trim().TrimEnd('.');
        }

        // Headings and list items often have no full stop; add one so the voice pauses.
        static void Sentence(string text, StringBuilder sb)
        {
            text = text.Trim();
            if (text == "") return;
            sb.Append(text);
            if (!".!?:;…".Contains(text[^1])) sb.Append('.');
            sb.Append('\n');
        }

        static void Inlines(ContainerInline source, StringBuilder sb)
        {
            foreach (var token in source)
                switch (token)
                {
                    case LiteralInline literal: sb.Append(literal.Content.ToString()); break;
                    case HtmlEntityInline entity: sb.Append(entity.Transcoded.ToString()); break;
                    case CodeInline code: sb.Append(code.Content); break;
                    case LineBreakInline: sb.Append(' '); break;
                    case AutolinkInline: sb.Append("link"); break;
                    case Markdig.Extensions.TaskLists.TaskList check: sb.Append(check.Checked ? "Done: " : "To do: "); break;
                    case ContainerInline inner: Inlines(inner, sb); break;
                }
        }

        // Web addresses become "link". Emoji and control characters (which speech engines name or choke on) go.
        static string Clean(string text)
        {
            var sb = new StringBuilder();
            foreach (var rune in Url.Replace(text, "link").EnumerateRunes())
            {
                if (rune.Value is '\n' or '\t') { sb.Append((char)rune.Value); continue; }
                var category = Rune.GetUnicodeCategory(rune);
                if (Rune.IsControl(rune) || rune.Value is 0xFFFD or 0xFE0F or 0x200D ||
                    category is System.Globalization.UnicodeCategory.OtherSymbol or System.Globalization.UnicodeCategory.PrivateUse) continue;
                sb.Append(rune.ToString());
            }
            return Spaces.Replace(sb.ToString(), " ").Trim();
        }
    }
}
