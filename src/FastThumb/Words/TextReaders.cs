using FastThumb.Layout;

namespace FastThumb.Words;

/// <summary>Plain text (Markdown is <see cref="MarkdownReader"/>).</summary>
internal static class TextReaders
{
    private sealed class LazyTextSource(string text) : IPageSource
    {
        public PageSetup Page => PageSetup.Default;
        public SkiaSharp.SKImage? LoadImage(string id) => null;

        public IEnumerable<Block> Blocks()
        {
            var run = new RunProps { Font = "Courier New", Size = 10.5f };
            var para = new ParaProps();
            var pos = 0;
            var lineNo = 0;
            while (pos <= text.Length)
            {
                if ((++lineNo & 255) == 0) Guard.Check();
                var nl = text.IndexOf('\n', pos);
                var end = nl < 0 ? text.Length : nl;
                var len = end - pos;
                if (len > 0 && text[end - 1] == '\r') len--;
                var paragraph = new Paragraph { Props = para, MarkProps = run };
                if (len > 0)
                {
                    var value = text.Substring(pos, len);
                    if (value.Contains('\t')) value = value.Replace("\t", "    ");
                    paragraph.Inlines.Add(new TextInline { Props = run, Text = value });
                }
                yield return paragraph;
                if (nl < 0) yield break;
                pos = nl + 1;
            }
        }
    }

    public static IPageSource ReadText(string text) => new LazyTextSource(text);
}
