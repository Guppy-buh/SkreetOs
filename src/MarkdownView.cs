using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Tables = Markdig.Extensions.Tables;

namespace SkreetOs
{
    // Render the parsed syntax directly. Never load HTML, XAML or remote images from a chat.
    public sealed class MarkdownView : RichTextBox
    {
        static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
            .DisableHtml().UsePipeTables()
            .UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough)
            .UseAutoLinks().UseTaskLists().Build();
        static readonly FontFamily Mono = new("Consolas");
        static Brush Code => (Brush)Application.Current.FindResource("Sunken");
        static Brush LinkColor => (Brush)Application.Current.FindResource("AccentText");
        static Brush Rule => (Brush)Application.Current.FindResource("LineStrong");

        // The text is about another computer's files (OthersPage.xaml): a path in it must never open what this PC happens to have there.
        public bool Elsewhere { get => (bool)GetValue(ElsewhereProperty); set => SetValue(ElsewhereProperty, value); }
        public static readonly DependencyProperty ElsewhereProperty = DependencyProperty.Register(nameof(Elsewhere), typeof(bool), typeof(MarkdownView),
            new PropertyMetadata(false, (d, _) => ((MarkdownView)d).RenderMessage(((MarkdownView)d).DataContext as ChatMessage)));   // a template may set it after the text

        public MarkdownView()
        {
            DataContextChanged += (_, e) => RenderMessage(e.NewValue as ChatMessage);
            var menu = new ContextMenu();
            menu.Items.Add(new MenuItem { Header = "Copy selection", Command = System.Windows.Input.ApplicationCommands.Copy, CommandTarget = this });
            var copy = new MenuItem { Header = "Copy original Markdown" };
            copy.Click += (_, _) =>
            {
                if (DataContext is ChatMessage m && m.HasText)
                    try { Clipboard.SetDataObject(m.Text, true); }
                    catch (System.Runtime.InteropServices.COMException) { System.Media.SystemSounds.Beep.Play(); }
            };
            menu.Items.Add(copy);
            ContextMenu = menu;
        }

        void RenderMessage(ChatMessage message)
        {
            var doc = new FlowDocument { PagePadding = new Thickness(0) };
            var text = message?.Text ?? "";
            looked.Clear();
            bool literal = message == null || message.IsUser || message.Speaker == "SkreetOs" || message.IsShellOutput;
            if (!literal && text.Length > 0 && text.Length <= 100000)
            {
                try
                {
                    var tree = Markdown.Parse(text, Pipeline);
                    RenderBlocks(tree, doc.Blocks);
                }
                catch (Exception) { doc.Blocks.Clear(); }
            }
            if (doc.Blocks.Count == 0) doc.Blocks.Add(new Paragraph(new Run(text)));
            doc.Blocks.LastBlock.Margin = new Thickness(0);
            Document = doc;
        }

        void RenderBlocks(ContainerBlock source, BlockCollection output)
        {
            foreach (var block in source)
            {
                System.Windows.Documents.Block result;
                switch (block)
                {
                    case CodeBlock code:
                        result = new Paragraph(new Run(code.Lines.ToString().TrimEnd('\r', '\n')))
                        {
                            FontFamily = Mono, FontSize = 13, Background = Code, Padding = new Thickness(10, 7, 10, 7)
                        };
                        break;
                    case ThematicBreakBlock:
                        result = new Paragraph { BorderBrush = Rule, BorderThickness = new Thickness(0, 1, 0, 0), LineHeight = 2 };
                        break;
                    case QuoteBlock quote:
                        var section = new Section { BorderBrush = LinkColor, BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(10, 0, 0, 0) };
                        RenderBlocks(quote, section.Blocks);
                        result = section;
                        break;
                    case ListBlock items:
                        var list = new List
                        {
                            MarkerStyle = items.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                            Padding = new Thickness(26, 0, 0, 0)
                        };
                        if (int.TryParse(items.OrderedStart, out int start) && start > 0) list.StartIndex = start;
                        foreach (var item in items.OfType<ListItemBlock>())
                        {
                            var entry = new ListItem { Margin = new Thickness(0, 0, 0, 3) };
                            RenderBlocks(item, entry.Blocks);
                            list.ListItems.Add(entry);
                        }
                        result = list;
                        break;
                    case Tables.Table table:
                        result = RenderTable(table);
                        break;
                    case LeafBlock leaf:
                        var paragraph = new Paragraph();
                        if (leaf is HeadingBlock heading)
                        {
                            paragraph.FontSize = heading.Level switch { 1 => 21, 2 => 18, _ => 15 };
                            paragraph.FontWeight = FontWeights.SemiBold;
                        }
                        if (leaf.Inline != null) RenderInlines(leaf.Inline, paragraph.Inlines);
                        result = paragraph;
                        break;
                    default: continue;
                }
                result.Margin = new Thickness(0, 0, 0, 7);
                output.Add(result);
            }
            if (output.LastBlock != null) output.LastBlock.Margin = new Thickness(0);
        }

        Table RenderTable(Tables.Table source)
        {
            var table = new Table { CellSpacing = 0, FontSize = 13 };
            var group = new TableRowGroup();
            table.RowGroups.Add(group);
            foreach (var row in source.OfType<Tables.TableRow>())
            {
                var line = new TableRow();
                if (row.IsHeader) { line.Background = Code; line.FontWeight = FontWeights.SemiBold; }
                foreach (var cell in row.OfType<Tables.TableCell>())
                {
                    var value = new TableCell { Padding = new Thickness(7, 5, 7, 5), BorderBrush = Rule, BorderThickness = new Thickness(0, 0, 0, 1) };
                    int column = line.Cells.Count;
                    if (column < source.ColumnDefinitions.Count)
                        value.TextAlignment = source.ColumnDefinitions[column].Alignment switch
                        {
                            Tables.TableColumnAlign.Right => TextAlignment.Right,
                            Tables.TableColumnAlign.Center => TextAlignment.Center,
                            _ => TextAlignment.Left
                        };
                    RenderBlocks(cell, value.Blocks);
                    line.Cells.Add(value);
                }
                group.Rows.Add(line);
            }
            return table;
        }

        void RenderInlines(ContainerInline source, InlineCollection output, bool insideLink = false)
        {
            var text = new System.Text.StringBuilder();   // Markdig cuts a_b.cs into pieces
            var escapes = new System.Collections.Generic.HashSet<int>();   // where it took a backslash: src\.github\a.yml is a path all the same
            foreach (var token in source)
            {
                if (token is LiteralInline literal)
                {
                    if (literal.IsFirstCharacterEscaped) { escapes.Add(text.Length); text.Append('\\'); }
                    text.Append(literal.Content.ToString());
                    if (token.NextSibling is not LiteralInline) { AddText(text.ToString(), escapes, output, insideLink); text.Clear(); escapes.Clear(); }
                    continue;
                }
                switch (token)
                {
                    case HtmlEntityInline entity: output.Add(new Run(entity.Transcoded.ToString())); break;
                    case CodeInline code:
                        var run = new Run(code.Content) { FontFamily = Mono, Background = Code, Foreground = LinkColor };
                        if (!insideLink && FileRefs.Parse(code.Content) is FileRef f && Existing(f) is string path)
                            output.Add(LocalLink.Create(path, f.Line, Project, LinkColor, run));
                        else output.Add(run);
                        break;
                    case LineBreakInline: output.Add(new LineBreak()); break;
                    case Markdig.Extensions.TaskLists.TaskList check: output.Add(new Run(check.Checked ? "☑ " : "☐ ")); break;
                    case AutolinkInline auto:
                        var url = MakeLink(auto.Url);
                        url.Inlines.Add(new Run(auto.Url));
                        output.Add(url);
                        break;
                    case ContainerInline inner:
                        Span span = inner is LinkInline link && !link.IsImage ? MakeLink(link.Url) : new Span();
                        if (inner is EmphasisInline emphasis)
                        {
                            if (emphasis.DelimiterChar == '~') span.TextDecorations = TextDecorations.Strikethrough;
                            else if (emphasis.DelimiterCount == 2) span.FontWeight = FontWeights.Bold;
                            else span.FontStyle = FontStyles.Italic;
                        }
                        RenderInlines(inner, span.Inlines, insideLink || inner is LinkInline);
                        output.Add(span);
                        break;
                    default: output.Add(new Run(token.ToString())); break;
                }
            }
        }

        string Project => (DataContext as ChatMessage)?.ProjectFolder;

        // Files that exist, looked up once per message, and not without end.
        readonly System.Collections.Generic.Dictionary<string, string> looked = new(StringComparer.OrdinalIgnoreCase);
        const int MaxLookups = 200;

        string Existing(FileRef f)
        {
            if (Elsewhere) return null;
            if (!looked.TryGetValue(f.Path, out var path) && looked.Count < MaxLookups) looked[f.Path] = path = LocalLink.Existing(f, Project);
            return path;
        }

        // escapes: backslashes in text that Markdown means as an escape. They show only in a file's name.
        void AddText(string text, System.Collections.Generic.HashSet<int> escapes, InlineCollection output, bool insideLink)
        {
            int at = 0;
            void Plain(int to) { if (string.Concat(text.Substring(at, to - at).Where((_, i) => !escapes.Contains(at + i))) is { Length: > 0 } words) output.Add(new Run(words)); }
            if (!insideLink && !Elsewhere)
                foreach (var f in FileRefs.Find(text))
                {
                    if (Existing(f) is not string path) continue;
                    Plain(f.Start);
                    output.Add(LocalLink.Create(path, f.Line, Project, LinkColor, new Run(text.Substring(f.Start, f.Length))));
                    at = f.Start + f.Length;
                }
            Plain(text.Length);
        }

        Span MakeLink(string target)
        {
            if (!Elsewhere && LocalLink.Linked(target, Project, out int line) is string path)
                return LocalLink.Create(path, line, Project, LinkColor);
            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) ||
                (uri.Scheme != "https" && uri.Scheme != "http") || string.IsNullOrEmpty(uri.Host))
                return new Span { ToolTip = target };
            var link = new Hyperlink { Foreground = LinkColor, ToolTip = uri.AbsoluteUri };
            link.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
                catch (System.ComponentModel.Win32Exception) { MessageBox.Show("Unable to open this link in the default browser."); }
            };
            return link;
        }
    }
}
