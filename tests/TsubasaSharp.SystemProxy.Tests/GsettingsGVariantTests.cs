namespace TsubasaSharp.SystemProxy.Tests;

public sealed class GsettingsGVariantTests
{
    [Theory]
    [InlineData("'manual'", "manual")]
    [InlineData("'manual'\n", "manual")]
    [InlineData("\"manual\"", "manual")]
    [InlineData("''", "")]
    public void ParseString_AcceptsGvariantStrings(string text, string expected)
    {
        Assert.Equal(expected, GsettingsGVariant.ParseString(text));
    }

    [Fact]
    public void ParseString_DecodesGvariantEscapes()
    {
        Assert.Equal("it's", GsettingsGVariant.ParseString("'it\\'s'"));
        Assert.Equal("a\\b", GsettingsGVariant.ParseString("'a\\\\b'"));
        Assert.Equal("line\nnext", GsettingsGVariant.ParseString("'line\\nnext'"));
        Assert.Equal("\u00e9", GsettingsGVariant.ParseString("'\\u00e9'"));
        Assert.Equal("\U0001F600", GsettingsGVariant.ParseString("'\\U0001F600'"));
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("'")]
    [InlineData("'abc")]
    [InlineData("'abc' trailing")]
    [InlineData("'\\q'")]
    [InlineData("'' ''")]
    [InlineData("@")]
    public void ParseString_RejectsMalformedInput(string text)
    {
        Assert.Throws<FormatException>(() => GsettingsGVariant.ParseString(text));
    }

    [Fact]
    public void ParseStringArray_ParsesListsEmptyArraysAndTypeAnnotation()
    {
        Assert.Equal(["localhost", "127.0.0.0/8"], GsettingsGVariant.ParseStringArray("['localhost', '127.0.0.0/8']"));
        Assert.Equal(["localhost"], GsettingsGVariant.ParseStringArray(" [ \"localhost\" ] \n"));
        Assert.Empty(GsettingsGVariant.ParseStringArray("@as []"));
        Assert.Empty(GsettingsGVariant.ParseStringArray("[]"));
        Assert.Equal(["a", "b"], GsettingsGVariant.ParseStringArray("[ 'a' , 'b' , ]"));
        Assert.Equal(["it's"], GsettingsGVariant.ParseStringArray("['it\\'s']"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("@ai []")]
    [InlineData("['a' 'b']")]
    [InlineData("['a', 1]")]
    [InlineData("['a'")]
    [InlineData("[] trailing")]
    [InlineData("'a'")]
    [InlineData("['a',, ]")]
    [InlineData("@as")]
    [InlineData("[1]")]
    public void ParseStringArray_RejectsMalformedInput(string text)
    {
        Assert.Throws<FormatException>(() => GsettingsGVariant.ParseStringArray(text));
    }

    [Theory]
    [InlineData("8080\n", 8080)]
    [InlineData("0", 0)]
    [InlineData("65535", 65535)]
    [InlineData("uint32 3128", 3128)]
    [InlineData(" 42 ", 42)]
    public void ParsePort_AcceptsGvariantIntegers(string text, int expected)
    {
        Assert.Equal(expected, GsettingsGVariant.ParsePort(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData("65536")]
    [InlineData("1.5")]
    [InlineData("uint32 -1")]
    [InlineData("8080 extra")]
    public void ParsePort_RejectsMalformedInput(string text)
    {
        Assert.Throws<FormatException>(() => GsettingsGVariant.ParsePort(text));
    }

    [Fact]
    public void FormatString_EscapesSpecialCharacters_AndRoundTrips()
    {
        Assert.Equal("'manual'", GsettingsGVariant.FormatString("manual"));
        Assert.Equal("''", GsettingsGVariant.FormatString(string.Empty));
        Assert.Equal("'it\\'s'", GsettingsGVariant.FormatString("it's"));
        Assert.Equal("'a\\\\b'", GsettingsGVariant.FormatString("a\\b"));

        string[] values = ["it's", "a\\b", "line\nnext", "tab\there", "\u00e9\U0001F600", "bell\u0007"];
        foreach (var value in values)
        {
            Assert.Equal(value, GsettingsGVariant.ParseString(GsettingsGVariant.FormatString(value)));
        }
    }

    [Fact]
    public void FormatStringArray_ProducesGvariantArray_AndRoundTrips()
    {
        Assert.Equal("[]", GsettingsGVariant.FormatStringArray([]));
        Assert.Equal("['localhost', '127.0.0.0/8']", GsettingsGVariant.FormatStringArray(["localhost", "127.0.0.0/8"]));

        string[] values = ["it's", "a\\b", "line\nnext", "", "\u00e9\U0001F600"];
        Assert.Equal(values, GsettingsGVariant.ParseStringArray(GsettingsGVariant.FormatStringArray(values)));
    }
}
