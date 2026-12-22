using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Soenneker.AngleSharp.Parser.Abstract;
using Soenneker.AngleSharp.Parser.Enums;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Hashing.XxHash;
using Soenneker.Html.Normalizer.Abstract;
using Soenneker.Html.Normalizer.Models;
using Soenneker.Html.Normalizer.Options;

namespace Soenneker.Html.Normalizer;

public sealed class HtmlNormalizer : IHtmlNormalizer
{
    private static readonly HashSet<string> WhitespaceSensitiveElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "pre", "textarea", "script", "style"
    };

    private static readonly HashSet<string> IdReferenceAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "for",
        "form",
        "headers",
        "list",
        "popovertarget",
        "aria-activedescendant",
        "aria-controls",
        "aria-describedby",
        "aria-details",
        "aria-errormessage",
        "aria-flowto",
        "aria-labelledby",
        "aria-owns"
    };

    private static readonly HtmlNormalizationOptions _defaults = new();
    private readonly IAngleSharpParser _angleSharpParser;
    private IElement? _emptyBody;

    public HtmlNormalizer(IAngleSharpParser angleSharpParser)
    {
        _angleSharpParser = angleSharpParser;
    }

    public async ValueTask<string> Normalize(string? html, HtmlNormalizationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        options ??= _defaults;
        string input = StripBom(html);
        string normalized = LooksLikeDocument(input)
            ? await NormalizeDocument(input, options, cancellationToken).NoSync()
            : await NormalizeFragment(input, options, cancellationToken).NoSync();

        if (options.Replacements.Count != 0)
        {
            foreach (HtmlNormalizationReplacement replacement in options.Replacements)
                normalized = replacement.Pattern.Replace(normalized, replacement.Replacement);
        }

        if (options.NormalizeLineEndings && normalized.Contains('\r'))
            normalized = normalized.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        return options.TrimResult ? normalized.Trim() : normalized;
    }

    public async ValueTask<HtmlNormalizationResult> NormalizeAndHash(string? html,
        HtmlNormalizationOptions? options = null, CancellationToken cancellationToken = default)
    {
        string normalized = await Normalize(html, options, cancellationToken).NoSync();
        return new HtmlNormalizationResult(normalized, ComputeHash(normalized));
    }

    public string ComputeHash(string value) => XxHash3Util.Hash(value);

    private async ValueTask<string> NormalizeDocument(string html, HtmlNormalizationOptions options,
        CancellationToken cancellationToken)
    {
        HtmlParser parser = await _angleSharpParser.Get(cancellationToken).NoSync();
        IHtmlDocument document = await parser.ParseDocumentAsync(html, cancellationToken).NoSync();
        NormalizeDom(document, options, cancellationToken);
        return document.ToHtml(HtmlMarkupFormatter.Instance);
    }

    private async ValueTask<string> NormalizeFragment(string html, HtmlNormalizationOptions options,
        CancellationToken cancellationToken)
    {
        HtmlParser parser = await _angleSharpParser.Get(AngleSharpContextType.Fast, cancellationToken).NoSync();
        cancellationToken.ThrowIfCancellationRequested();
        bool reuseBody = options.RemoveSelectors.Count == 0;
        // Selectors must still be evaluated, even for text-only fragments.
        if (reuseBody && IsCanonicalFragment(html, options.RemoveInterElementWhitespace))
            return html;

        IElement? context = reuseBody ? Interlocked.Exchange(ref _emptyBody, null) : null;
        if (context is null)
        {
            IHtmlDocument document = parser.ParseDocument("<body></body>");
            context = document.Body ?? document.CreateElement("body");
        }

        INodeList nodes = parser.ParseFragment(html, context);

        // Reuse AngleSharp's temporary body unless selectors need the original html ancestors.
        if (reuseBody && nodes.Length > 0 && nodes[0].Parent is IHtmlBodyElement body &&
            ReferenceEquals(body.ChildNodes, nodes))
        {
            // ParseFragment clones the context. Only retain the untouched empty body, never the parsed tree.
            if (!ReferenceEquals(body.Owner, context.Owner) && !context.HasChildNodes)
                Interlocked.CompareExchange(ref _emptyBody, context, null);
            context = body;
        }
        else if (nodes.Length == 1)
            context.AppendChild(nodes[0]);
        else if (nodes.Length > 1)
        {
            foreach (INode node in nodes.ToArray())
                context.AppendChild(node);
        }

        NormalizeDom(context, options, cancellationToken);

        return context.InnerHtml;
    }

    private static bool IsCanonicalFragment(ReadOnlySpan<char> html, bool removeWhitespace)
    {
        if (html.IsEmpty)
            return true;

        if (html[0] == '<')
        {
            if (html.StartsWith("<p>") && html.EndsWith("</p>"))
                html = html[3..^4];
            else if (html.StartsWith("<div>") && html.EndsWith("</div>"))
                html = html[5..^6];
            else if (html.StartsWith("<span>") && html.EndsWith("</span>"))
                html = html[6..^7];
            else
                return false;
        }

        // Printable ASCII without markup or entities needs no escaping or line-ending changes.
        return !html.ContainsAny('<', '>', '&') && !html.ContainsAnyExceptInRange(' ', '~') &&
               (!removeWhitespace || html.IsEmpty || !html.IsWhiteSpace());
    }

    private static void NormalizeDom(INode root, HtmlNormalizationOptions options, CancellationToken cancellationToken)
    {
        // Custom selectors must see the tree after style and script removal.
        bool removeDuringWalk = options.RemoveSelectors.Count == 0;
        if (!removeDuringWalk && root is IParentNode parent)
        {
            if (options.RemoveStyleElements)
                RemoveElements(parent.QuerySelectorAll("style"));

            if (options.RemoveNonJsonLdScriptElements)
                RemoveElements(parent.QuerySelectorAll("script"), keepJsonLd: true);

            foreach (string selector in options.RemoveSelectors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RemoveElements(parent.QuerySelectorAll(selector));
            }
        }

        List<IAttr>? attributes = null;
        NormalizeNode(root, options, removeDuringWalk, false, ref attributes, cancellationToken);
    }

    private static void NormalizeNode(INode node, HtmlNormalizationOptions options, bool removeDuringWalk, bool preserveWhitespace,
        ref List<IAttr>? attributes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is IElement element)
        {
            if (!preserveWhitespace && options.RemoveInterElementWhitespace)
                preserveWhitespace = WhitespaceSensitiveElements.Contains(element.LocalName);
            NormalizeAttributes(element, options, ref attributes);
        }

        // Walking backwards keeps indexes valid when comments or whitespace are removed.
        INodeList children = node.ChildNodes;
        for (int i = children.Length - 1; i >= 0; i--)
        {
            INode child = children[i];
            if (options.RemoveComments && child.NodeType == NodeType.Comment)
            {
                node.RemoveChild(child);
                continue;
            }

            if (options.RemoveInterElementWhitespace && !preserveWhitespace && child is IText text &&
                string.IsNullOrWhiteSpace(text.Data))
            {
                node.RemoveChild(child);
                continue;
            }

            if (child is not IElement childElement)
                continue;

            if (removeDuringWalk && (options.RemoveStyleElements && childElement.LocalName == "style" ||
                options.RemoveNonJsonLdScriptElements && childElement.LocalName == "script" && !IsJsonLd(childElement)))
            {
                node.RemoveChild(child);
                continue;
            }

            NormalizeNode(child, options, removeDuringWalk, preserveWhitespace, ref attributes, cancellationToken);
        }
    }

    private static void NormalizeAttributes(IElement element, HtmlNormalizationOptions options,
        ref List<IAttr>? scratch)
    {
        INamedNodeMap attributes = element.Attributes;
        if (attributes.Length == 0)
            return;

        bool sorted = true;
        bool canSort = options.SortAttributes;
        string? nextName = null;
        for (int i = attributes.Length - 1; i >= 0; i--)
        {
            IAttr attribute = attributes[i]!;
            bool remove = options.RemoveAttributes.Count != 0 && options.RemoveAttributes.Contains(attribute.Name) ||
                          options.RemoveNonceAttributes &&
                          attribute.Name.Equals("nonce", StringComparison.OrdinalIgnoreCase) ||
                          options.RemoveBlazorElementReferenceAttributes &&
                          attribute.Name.StartsWith("_bl_", StringComparison.OrdinalIgnoreCase) ||
                          options.RemoveIdAttributes &&
                          attribute.Name.Equals("id", StringComparison.OrdinalIgnoreCase) ||
                          options.RemoveIdReferenceAttributes &&
                          IdReferenceAttributes.Contains(attribute.Name);

            if (remove)
            {
                element.RemoveAttribute(attribute.Name);
                continue;
            }

            canSort &= attribute.NamespaceUri is null;
            if (canSort && nextName is not null && string.CompareOrdinal(attribute.Name, nextName) > 0)
                sorted = false;
            nextName = attribute.Name;
        }

        if (!canSort || sorted)
            return;

        scratch ??= new List<IAttr>(attributes.Length);
        scratch.Clear();
        for (int i = 0; i < attributes.Length; i++)
            scratch.Add(attributes[i]!);

        scratch.Sort(static (x, y) => string.CompareOrdinal(x.Name, y.Name));
        foreach (IAttr attribute in scratch)
            element.RemoveAttribute(attribute.Name);

        foreach (IAttr attribute in scratch)
            attributes.SetNamedItem(attribute);
    }

    private static bool IsJsonLd(IElement script) =>
        script.GetAttribute("type").AsSpan().Trim().Equals("application/ld+json", StringComparison.OrdinalIgnoreCase);

    private static void RemoveElements(IHtmlCollection<IElement> elements, bool keepJsonLd = false)
    {
        for (int i = elements.Length - 1; i >= 0; i--)
        {
            IElement element = elements[i];
            if (!keepJsonLd || !IsJsonLd(element))
                element.Remove();
        }
    }

    private static readonly SearchValues<string> _documentMarkers =
        SearchValues.Create(["<!DOCTYPE", "<html", "<head", "<body"], StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeDocument(string html) => html.AsSpan().ContainsAny(_documentMarkers);

    private static string StripBom(string value) => value.Length > 0 && value[0] == '\uFEFF' ? value[1..] : value;
}
