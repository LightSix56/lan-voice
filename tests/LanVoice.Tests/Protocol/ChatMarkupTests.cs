using LanVoice.Core.Protocol;

namespace LanVoice.Tests.Protocol;

public class ChatMarkupTests
{
    private static string Dump(string text, params string[] names) =>
        string.Join(" | ", ChatMarkup.Parse(text, names).Select(s => $"{s.Kind}:{s.Text}"));

    [Fact]
    public void Parses_BasicFormatting()
    {
        Assert.Equal("Text:это  | Bold:жирно | Text: и  | Italic:курсив | Text: и  | Code:x = 1",
            Dump("это **жирно** и *курсив* и `x = 1`"));
        Assert.Equal("Underline:подчёрк | Text:  | Strike:зачёрк | Text:  | Spoiler:спойлер",
            Dump("__подчёрк__ ~~зачёрк~~ ||спойлер||"));
        Assert.Equal("Italic:snake", Dump("_snake_"));
    }

    [Fact]
    public void CodeBlock_KeepsContentVerbatim()
    {
        Assert.Equal("Text:смотри: | CodeBlock:var a = **b**;\nreturn a;",
            Dump("смотри:```cs\nvar a = **b**;\nreturn a;\n```"));
    }

    [Fact]
    public void Links_StopBeforeTrailingPunctuation()
    {
        Assert.Equal("Text:глянь  | Link:https://example.com/a?b=1 | Text:, ок",
            Dump("глянь https://example.com/a?b=1, ок"));
        Assert.Equal("Text:(ссылка  | Link:http://x.ru/путь | Text:)", Dump("(ссылка http://x.ru/путь)"));
    }

    [Fact]
    public void Does_NotTreatMathOrSnakeCaseAsItalic()
    {
        Assert.Equal("Text:2*3*4 и my_var_name", Dump("2*3*4 и my_var_name"));
    }

    [Fact]
    public void Mentions_MatchKnownNamesOnly_LongestFirst()
    {
        Assert.Equal("Mention:@Аня Петрова | Text:, привет и  | Mention:@everyone | Text: а @Вася нет",
            Dump("@Аня Петрова, привет и @everyone а @Вася нет", "Аня", "Аня Петрова"));
        Assert.Equal("Text:mail@Аня.ру", Dump("mail@Аня.ру", "Аня"));
    }

    [Fact]
    public void Mentions_Detection()
    {
        Assert.True(ChatMarkup.Mentions("эй @даня глянь", "Даня"));
        Assert.True(ChatMarkup.Mentions("@все сбор", "Даня"));
        Assert.True(ChatMarkup.Mentions("@everyone!", "Даня"));
        Assert.False(ChatMarkup.Mentions("эй @данила", "Даня"));
        Assert.False(ChatMarkup.Mentions("`@Даня` в коде", "Даня"));
        Assert.False(ChatMarkup.Mentions("это бывает @всегда так", "Даня"));
        Assert.False(ChatMarkup.Mentions("@everyone123 привет", "Даня"));
        Assert.False(ChatMarkup.Mentions("`@все` в коде", "Даня"));
    }

    [Fact]
    public void PlainText_HidesSpoilersAndTruncates()
    {
        Assert.Equal("ответ: ▒▒▒ и жирно", ChatMarkup.ToPlainText("ответ: ||тайна|| и **жирно**"));
        Assert.Equal("абвгд…", ChatMarkup.ToPlainText("абвгдеёжз", 5));
    }
}
