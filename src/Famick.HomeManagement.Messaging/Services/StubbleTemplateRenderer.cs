using System.Collections.Concurrent;
using System.Reflection;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Messaging.Interfaces;
using Famick.HomeManagement.Domain.Enums;
using Microsoft.Extensions.Logging;
using Stubble.Core;
using Stubble.Core.Builders;

namespace Famick.HomeManagement.Messaging.Services;

/// <summary>
/// Renders Mustache templates loaded from embedded resources using Stubble.
/// Templates are cached after first load.
/// </summary>
public class StubbleTemplateRenderer : ITemplateRenderer
{
    private readonly StubbleVisitorRenderer _stubble;
    private readonly StubbleVisitorRenderer _plainStubble;
    private readonly ILogger<StubbleTemplateRenderer> _logger;
    private readonly ConcurrentDictionary<string, string?> _templateCache = new();
    private readonly Assembly _assembly;
    private readonly string _resourcePrefix;
    private string? _layoutTemplate;

    public StubbleTemplateRenderer(ILogger<StubbleTemplateRenderer> logger)
    {
        _logger = logger;
        _stubble = new StubbleBuilder().Build();

        // The same templates render into two very different destinations. A two-brace tag
        // HTML-escapes, which is right for the HTML body and wrong everywhere else: a subject
        // is a mail header, and the text alternative, SMS, push and in-app copy are never
        // parsed as HTML. Escaping there turns "Grandma's" into "Grandma&#39;s" and — worse —
        // breaks any link carrying a query string, because "&" becomes "&amp;".
        //
        // Rather than ask every template to remember triple braces, the plain-text renderer
        // simply does not encode. Triple braces still work; they are just no longer load-bearing.
        _plainStubble = new StubbleBuilder()
            .Configure(settings => settings.SetEncodingFunction(value => value))
            .Build();
        _assembly = typeof(StubbleTemplateRenderer).Assembly;
        _resourcePrefix = "Famick.HomeManagement.Messaging.Templates.Templates.";
    }

    public async Task<string> RenderAsync(
        MessageType type,
        TransportChannel channel,
        IMessageData data,
        CancellationToken cancellationToken = default)
    {
        return await RenderAsync(type, channel, data, layoutContext: null, cancellationToken);
    }

    /// <summary>
    /// Renders a template with additional layout context (e.g., compliance footer data).
    /// </summary>
    public async Task<string> RenderAsync(
        MessageType type,
        TransportChannel channel,
        IMessageData data,
        IDictionary<string, object>? layoutContext,
        CancellationToken cancellationToken = default)
    {
        var templateKey = GetTemplateKey(type, channel);
        var template = LoadTemplate(templateKey);

        if (template is null)
            throw new InvalidOperationException($"Template not found: {templateKey}");

        // Merge IMessageData properties with layout context (e.g., BaseUrl)
        // so content templates can reference both data fields and context variables
        object renderContext = data;
        if (layoutContext is not null && layoutContext.Count > 0)
        {
            var merged = new Dictionary<string, object>();
            foreach (var prop in data.GetType().GetProperties())
            {
                var value = prop.GetValue(data);
                if (value is not null)
                    merged[prop.Name] = value;
            }
            foreach (var kvp in layoutContext)
                merged.TryAdd(kvp.Key, kvp.Value);
            renderContext = merged;
        }

        var renderer = channel == TransportChannel.EmailHtml ? _stubble : _plainStubble;
        var rendered = await renderer.RenderAsync(template, renderContext);

        // Wrap email-html content in the shared layout
        if (channel == TransportChannel.EmailHtml)
        {
            var layout = LoadLayoutTemplate();
            if (layout is not null)
            {
                var context = new Dictionary<string, object> { { "content", rendered } };

                if (layoutContext is not null)
                {
                    foreach (var kvp in layoutContext)
                        context[kvp.Key] = kvp.Value;
                }

                rendered = await _stubble.RenderAsync(layout, context);
            }
        }

        return rendered;
    }

    public bool HasTemplate(MessageType type, TransportChannel channel)
    {
        var templateKey = GetTemplateKey(type, channel);
        return LoadTemplate(templateKey) is not null;
    }

    /// <summary>
    /// Validates that all expected templates exist. Call during startup for fail-fast behavior.
    /// </summary>
    public void ValidateAllTemplatesExist()
    {
        var missing = new List<string>();

        foreach (var type in Enum.GetValues<MessageType>())
        {
            // Built by the upcoming-reminders feed, never rendered from templates
            if (type.IsFeedOnly())
                continue;

            var isTransactional = type.IsTransactional();

            // All types need email-html, email-text, and subject
            ValidateTemplate(type, TransportChannel.EmailHtml, missing);
            ValidateTemplate(type, TransportChannel.EmailText, missing);

            // Subject template (special — not a TransportChannel, loaded by convention)
            var subjectKey = GetSubjectTemplateKey(type);
            if (LoadTemplate(subjectKey) is null)
                missing.Add(subjectKey);

            // Non-transactional types need push, in-app, and sms templates
            if (!isTransactional)
            {
                ValidateTemplate(type, TransportChannel.Push, missing);
                ValidateTemplate(type, TransportChannel.InApp, missing);
                ValidateTemplate(type, TransportChannel.Sms, missing);
            }
        }

        if (missing.Count > 0)
        {
            var missingList = string.Join(", ", missing);
            throw new InvalidOperationException($"Missing message templates: {missingList}");
        }

        _logger.LogInformation("All message templates validated successfully");
    }

    /// <summary>
    /// Renders the subject template for a message type.
    /// </summary>
    public async Task<string> RenderSubjectAsync(
        MessageType type,
        IMessageData data,
        CancellationToken cancellationToken = default)
    {
        var templateKey = GetSubjectTemplateKey(type);
        var template = LoadTemplate(templateKey);

        if (template is null)
            throw new InvalidOperationException($"Subject template not found: {templateKey}");

        return SanitizeSubject(await _plainStubble.RenderAsync(template, data));
    }

    /// <summary>
    /// Flattens a rendered subject to a single line.
    /// </summary>
    /// <remarks>
    /// A subject is a mail header, and <c>System.Net.Mail</c> refuses one containing CR or
    /// LF outright — header-injection protection — by throwing "the specified string is
    /// not in the form required for a subject". The message never names the header, so the
    /// failure is hard to place, and the usual cause is invisible: a template file saved
    /// with a trailing newline, which every editor adds by default.
    /// <para>
    /// A multi-line subject is always a template mistake rather than an intention, so it
    /// is folded into one line here instead of being allowed to stop the send.
    /// </para>
    /// </remarks>
    private static string SanitizeSubject(string subject)
    {
        if (string.IsNullOrEmpty(subject)) return subject;

        return subject
            .Replace("\r\n", " ")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
    }

    private void ValidateTemplate(MessageType type, TransportChannel channel, List<string> missing)
    {
        var key = GetTemplateKey(type, channel);
        if (LoadTemplate(key) is null)
            missing.Add(key);
    }

    private string? LoadTemplate(string templateKey)
    {
        return _templateCache.GetOrAdd(templateKey, key =>
        {
            var resourceName = $"{_resourcePrefix}{key}";
            using var stream = _assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                _logger.LogDebug("Template resource not found: {ResourceName}", resourceName);
                return null;
            }

            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        });
    }

    private string? LoadLayoutTemplate()
    {
        if (_layoutTemplate is not null)
            return _layoutTemplate;

        var resourceName = $"{_resourcePrefix}_layout.email_html.mustache";
        using var stream = _assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            // Try alternate naming convention
            var altResourceName = $"{_resourcePrefix}_layout.email-html.mustache";
            using var altStream = _assembly.GetManifestResourceStream(altResourceName);
            if (altStream is null)
            {
                _logger.LogWarning("Layout template not found");
                return null;
            }
            using var altReader = new StreamReader(altStream);
            _layoutTemplate = altReader.ReadToEnd();
            return _layoutTemplate;
        }

        using var reader = new StreamReader(stream);
        _layoutTemplate = reader.ReadToEnd();
        return _layoutTemplate;
    }

    private static string GetTemplateKey(MessageType type, TransportChannel channel)
    {
        var typeName = type.ToString();
        var channelName = channel switch
        {
            TransportChannel.EmailHtml => "email-html",
            TransportChannel.EmailText => "email-text",
            TransportChannel.Sms => "sms",
            TransportChannel.Push => "push",
            TransportChannel.InApp => "in-app",
            _ => throw new ArgumentOutOfRangeException(nameof(channel))
        };

        // Embedded resources use dots for directory separators
        return $"{typeName}.{channelName}.mustache";
    }

    private static string GetSubjectTemplateKey(MessageType type)
    {
        return $"{type}.subject.mustache";
    }
}
