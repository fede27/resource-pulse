using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Fluid;
using Microsoft.Extensions.FileProviders;

namespace TimeSloth.Mail;

/// <summary>
/// Renders the mails under <c>Templates/</c>. One mail is a folder with a folder per
/// language: <c>{name}/{language}/subject.txt.liquid</c>, <c>body.html.liquid</c> and
/// <c>body.txt.liquid</c>; the HTML body is placed inside <c>layout.html.liquid</c>.
/// </summary>
/// <remarks>
/// The templates read the model's properties in snake_case. A name they misspell is an
/// error, not a blank in somebody's mail. In HTML every value is encoded: names typed
/// by people end up there.
/// </remarks>
public sealed class MailTemplates
{
    private static readonly FluidParser Parser = new();

    /// <summary>Encodes what HTML requires and leaves accented letters readable.</summary>
    private static readonly HtmlEncoder Html = HtmlEncoder.Create(UnicodeRanges.All);

    private readonly IFileProvider _files = new ManifestEmbeddedFileProvider(typeof(MailTemplates).Assembly, "Templates");
    private readonly ConcurrentDictionary<string, IFluidTemplate> _parsed = new();
    private readonly TemplateOptions _options;

    public MailTemplates() => _options = new TemplateOptionsBuilder()
        .WithFileProvider(new FileProviderTemplateFileProvider(_files))
        .WithModelNamesComparer(StringComparers.SnakeCase)
        .WithStrictVariables()
        .WithStrictFilters()
        .Build();

    public bool Exists(string name, string language) =>
        _files.GetFileInfo($"{name}/{language}/subject.txt.liquid").Exists;

    /// <param name="name">The mail's folder.</param>
    /// <param name="language">The folder of the language inside it.</param>
    /// <param name="to">The recipient.</param>
    /// <param name="model">What the templates may read, <c>AppUrl</c> included: the layout links to it.</param>
    public async Task<OutgoingMail> RenderAsync(string name, string language, string to, object model)
    {
        var folder = $"{name}/{language}";

        var subject = (await Template($"{folder}/subject.txt.liquid").RenderAsync(Context())).Trim();
        var text = await Template($"{folder}/body.txt.liquid").RenderAsync(Context());
        var content = await Template($"{folder}/body.html.liquid").RenderAsync(Context(), Html);

        var layout = Context();
        layout.SetValue("language", language);
        layout.SetValue("subject", subject);
        layout.SetValue("content", content);
        var html = await Template("layout.html.liquid").RenderAsync(layout, Html);

        return new OutgoingMail(to, subject, text, html);

        // The culture writes the dates in the language of the mail.
        TemplateContext Context() => new(model, _options) { CultureInfo = CultureInfo.GetCultureInfo(language) };
    }

    private IFluidTemplate Template(string path) => _parsed.GetOrAdd(path, p =>
    {
        using var reader = new StreamReader(_files.GetFileInfo(p).CreateReadStream());
        return Parser.Parse(reader.ReadToEnd());
    });
}
