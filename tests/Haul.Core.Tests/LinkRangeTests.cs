using Haul.Core.Links;

namespace Haul.Core.Tests;

public sealed class LinkRangeTests
{
    private static LinkRange One(string text) => Assert.Single(LinkRange.Find(text).Ranges);

    [Fact]
    public void Leading_zeros_keep_their_width()
    {
        var range = One("https://a.test/pics/img_[001-200].jpg");
        Assert.Equal(200, range.Count);
        Assert.Equal("https://a.test/pics/img_001.jpg", range.Links[0]);
        Assert.Equal("https://a.test/pics/img_200.jpg", range.Links[^1]);
        Assert.Equal("img", range.Package);
        Assert.Equal(["https://a.test/8", "https://a.test/9", "https://a.test/10"], One("https://a.test/[8-10]").Links);
    }

    [Fact]
    public void Letters_descending_and_several_ranges_work()
    {
        Assert.Equal(["https://a.test/c", "https://a.test/b", "https://a.test/a"], One("https://a.test/[c-a]").Links);
        Assert.Equal(["https://a.test/1/a.zip", "https://a.test/1/b.zip", "https://a.test/2/a.zip", "https://a.test/2/b.zip"],
            One("https://a.test/[1-2]/[a-b].zip").Links);
        Assert.Equal("comic", One("https://a.test/comic/[01-20].jpg").Package);
    }

    [Fact]
    public void The_rest_of_the_text_keeps_its_own_links()
    {
        var (ranges, remaining) = LinkRange.Find("Get https://a.test/x[1-3].zip, and https://b.test/y.zip too.");
        Assert.Equal("https://a.test/x3.zip", Assert.Single(ranges).Links[^1]);
        Assert.Equal("https://b.test/y.zip", Assert.Single(LinkExtractor.Extract(remaining)).AbsoluteUri);
    }

    [Theory]
    [InlineData("https://a.test/Show[12].zip")]
    [InlineData("https://a.test/x[5-5].zip")]
    [InlineData("https://a.test/x[1-c].zip")]
    [InlineData("http://[::1]/file.zip")]
    [InlineData("no links [1-3]")]
    public void Other_brackets_are_not_ranges(string text)
    {
        Assert.Empty(LinkRange.Find(text).Ranges);
        Assert.Equal(text, LinkRange.Find(text).Remaining);
    }

    [Theory]
    [InlineData("https://a.test/[1-999999999].jpg", 999_999_999)]
    [InlineData("https://a.test/[1-5001].jpg", 5001)]
    [InlineData("https://a.test/[1-5000]/[1-2].jpg", 10_000)]
    public void Too_many_are_counted_but_not_made(string text, long count)
    {
        var range = One(text);
        Assert.Equal(count, range.Count);
        Assert.Empty(range.Links);
    }

    [Fact]
    public void Absurd_combinations_dont_overflow() =>
        Assert.True(One("https://a.test/[0-999999999]/[0-999999999]/[0-999999999]/[0-999999999]").Count > LinkRange.Max);
}
