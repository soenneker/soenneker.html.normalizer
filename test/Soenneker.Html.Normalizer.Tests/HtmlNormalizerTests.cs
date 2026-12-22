using System.Text.RegularExpressions;
using System.Threading;
using System;
using System.Threading.Tasks;
using Soenneker.Html.Normalizer.Abstract;
using Soenneker.Html.Normalizer.Models;
using Soenneker.Html.Normalizer.Options;
using Soenneker.Tests.HostedUnit;

namespace Soenneker.Html.Normalizer.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public sealed class HtmlNormalizerTests : HostedUnitTest
{
    private readonly IHtmlNormalizer _normalizer;

    public HtmlNormalizerTests(Host host) : base(host)
    {
        _normalizer = Resolve<IHtmlNormalizer>(true);
    }

    [Test]
    public async ValueTask Runtime_artifacts_produce_the_same_normalized_html(CancellationToken cancellationToken)
    {
        const string first = """
            <main nonce="first" _bl_123="">
              <!-- render marker -->
              <style>.first { color: red; }</style>
              <script>window.runtimeId = 'first';</script>
              <h1 class="title" id="hero">Example Site</h1>
            </main>
            """;
        const string second = """
            <main _bl_456="" nonce="second"><style>.second { color: blue; }</style>
              <script>window.runtimeId = 'second';</script><!-- another marker -->
              <h1 id="hero" class="title">Example Site</h1></main>
            """;

        string normalizedFirst = await _normalizer.Normalize(first, cancellationToken: cancellationToken);
        string normalizedSecond = await _normalizer.Normalize(second, cancellationToken: cancellationToken);

        await Assert.That(normalizedFirst).IsEqualTo(normalizedSecond);
    }

    [Test]
    public async ValueTask JsonLd_and_indexable_content_are_preserved(CancellationToken cancellationToken)
    {
        const string original = """
            <html><head><script type="application/ld+json">{"name":"Original"}</script></head>
            <body><a href="/pricing">Original content</a></body></html>
            """;
        const string changed = """
            <html><head><script type="application/ld+json">{"name":"Changed"}</script></head>
            <body><a href="/contact">Changed content</a></body></html>
            """;

        string normalizedOriginal = await _normalizer.Normalize(original, cancellationToken: cancellationToken);
        string normalizedChanged = await _normalizer.Normalize(changed, cancellationToken: cancellationToken);

        await Assert.That(normalizedOriginal).Contains("application/ld+json");
        await Assert.That(normalizedOriginal).IsNotEqualTo(normalizedChanged);
    }

    [Test]
    public async ValueTask Custom_replacements_normalize_application_generated_values(CancellationToken cancellationToken)
    {
        var options = new HtmlNormalizationOptions();
        options.Replacements.Add(new HtmlNormalizationReplacement(
            "session-[a-f0-9]{32}", "session-id", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

        const string first = "<div data-session=\"session-342082340f974064841b23af31f8abf4\">Content</div>";
        const string second = "<div data-session=\"session-972d5276a61546eea574e1373ef559d6\">Content</div>";

        await Assert.That(await _normalizer.Normalize(first, options, cancellationToken: cancellationToken))
                    .IsEqualTo(await _normalizer.Normalize(second, options, cancellationToken: cancellationToken));
    }

    [Test]
    public async ValueTask String_replacements_have_a_bounded_match_timeout(CancellationToken cancellationToken)
    {
        var replacement = new HtmlNormalizationReplacement("generated-[0-9]+", "generated-id");

        await Assert.That(replacement.Pattern.MatchTimeout).IsEqualTo(TimeSpan.FromSeconds(1));
    }

    [Test]
    public async ValueTask Randomized_ids_and_their_references_are_removed_by_default(CancellationToken cancellationToken)
    {
        const string first = """
            <section id="panel-342082340f974064841b23af31f8abf4" aria-labelledby="title-342082340f974064841b23af31f8abf4">
              <h2 id="title-342082340f974064841b23af31f8abf4">Cookies</h2>
              <label for="input-342082340f974064841b23af31f8abf4">Choice</label>
              <input id="input-342082340f974064841b23af31f8abf4">
            </section>
            """;
        const string second = """
            <section id="panel-972d5276a61546eea574e1373ef559d6" aria-labelledby="title-972d5276a61546eea574e1373ef559d6">
              <h2 id="title-972d5276a61546eea574e1373ef559d6">Cookies</h2>
              <label for="input-972d5276a61546eea574e1373ef559d6">Choice</label>
              <input id="input-972d5276a61546eea574e1373ef559d6">
            </section>
            """;

        await Assert.That(await _normalizer.Normalize(first, cancellationToken: cancellationToken)).IsEqualTo(await _normalizer.Normalize(second, cancellationToken: cancellationToken));
    }

    [Test]
    public async ValueTask Selectors_and_attributes_can_be_removed(CancellationToken cancellationToken)
    {
        var options = new HtmlNormalizationOptions();
        options.RemoveSelectors.Add("[data-runtime]");
        options.RemoveAttributes.Add("data-request-id");

        const string html = "<main data-request-id=\"abc\"><span data-runtime>noise</span><p>Content</p></main>";
        string normalized = await _normalizer.Normalize(html, options, cancellationToken: cancellationToken);

        await Assert.That(normalized).IsEqualTo("<main><p>Content</p></main>");
    }

    [Test]
    public async ValueTask Normalize_and_hash_returns_a_repeatable_xxhash3_hash(CancellationToken cancellationToken)
    {
        HtmlNormalizationResult first = await _normalizer.NormalizeAndHash("<main id='content' class='page'>Example Site</main>", cancellationToken: cancellationToken);
        HtmlNormalizationResult second = await _normalizer.NormalizeAndHash("<main class=\"page\" id=\"content\">Example Site</main>", cancellationToken: cancellationToken);

        await Assert.That(first.Html).IsEqualTo(second.Html);
        await Assert.That(first.Hash).IsEqualTo(second.Hash);
        await Assert.That(first.Hash.Length).IsEqualTo(16);
    }

    [Test]
    public async ValueTask Fragment_selectors_see_the_document_after_runtime_elements_are_removed(CancellationToken cancellationToken)
    {
        var options = new HtmlNormalizationOptions { RemoveSelectors = { "html > body > p:first-child" } };
        const string html = "<style>x</style><script>y</script><p>remove</p><p>keep</p>";
        string normalized = await _normalizer.Normalize(html, options, cancellationToken);

        await Assert.That(normalized).IsEqualTo("<p>keep</p>");
    }

    [Test]
    public async ValueTask Fragment_sorting_preserves_values_and_json_ld(CancellationToken cancellationToken)
    {
        const string html = """<p z="a&amp;b" id="x" a="1">hi</p><script type=" Application/LD+JSON ">{}</script><script>remove</script>""";
        const string expected = """<p a="1" z="a&amp;b">hi</p><script type=" Application/LD+JSON ">{}</script>""";

        await Assert.That(await _normalizer.Normalize(html, cancellationToken: cancellationToken)).IsEqualTo(expected);
    }

    [Test]
    public async ValueTask Concurrent_fragments_do_not_share_content(CancellationToken cancellationToken)
    {
        await Parallel.ForAsync(0, 128, cancellationToken, async (index, token) =>
        {
            string html = $"<div>{index}</div><span>{index}</span>";
            string normalized = await _normalizer.Normalize(html, cancellationToken: token);
            await Assert.That(normalized).IsEqualTo(html);
        });
    }

    [Test]
    public async ValueTask Simple_fragments_still_apply_options_and_hash_the_final_result(CancellationToken cancellationToken)
    {
        var options = new HtmlNormalizationOptions { TrimResult = false };
        options.Replacements.Add(new HtmlNormalizationReplacement("hello", "hi\r\nthere"));
        var result = await _normalizer.NormalizeAndHash("  hello  ", options, cancellationToken);
        await Assert.That(result.Html).IsEqualTo("  hi\nthere  ");
        await Assert.That(result.Hash).IsEqualTo(_normalizer.ComputeHash(result.Html));
        await Assert.That(await _normalizer.Normalize("<p>  </p>", options, cancellationToken)).IsEqualTo("<p></p>");
        options.RemoveInterElementWhitespace = false;
        await Assert.That(await _normalizer.Normalize("<p>  </p>", options, cancellationToken)).IsEqualTo("<p>  </p>");
        options.RemoveSelectors.Add("p");
        await Assert.That(await _normalizer.Normalize("<p>hello</p>", options, cancellationToken)).IsEqualTo("");
    }
}
