using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using BHS.CRG.Tests.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace BHS.CRG.Tests.Onec;

internal sealed class OnecSettingsPublication : IAsyncDisposable
{
    internal const string Login = "synthetic";
    internal const string Password = "enc:v1:synthetic-presentation-password";
    internal static readonly Guid ProductId = new("10000000-0000-4000-8000-000000000002");
    private const string RootPath = "/odata/standard.odata/";
    private readonly WebApplication _app;
    private readonly X509Certificate2? _certificate;
    private readonly string _metadata;
    private readonly string _product;
    private readonly string _work;
    private static readonly Guid WorkId = new("10000000-0000-4000-8000-000000000004");
    private int _requests;

    internal string Root => _app.Urls.Single() + RootPath;
    internal int Requests => Volatile.Read(ref _requests);
    internal bool DenyCollection { get; set; }
    internal bool Empty { get; set; }
    internal bool MissingItemType { get; set; }
    internal string? RedirectTo { get; set; }
    internal bool HoldFullRead { get; set; }
    internal TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private OnecSettingsPublication(string name, bool tls)
    {
        _metadata = File.ReadAllText(Path.Combine(SourceTree.SolutionDir, "BHS.CRG.Tests", "Onec",
            "Fixtures", "Unf", "metadata.xml"));
        _product = $$"""
            {"Ref_Key":"{{ProductId:D}}","Description":"{{name}}","Code":"SYN-002",
            "IsFolder":false,"DeletionMark":false,"Parent_Key":null,"Артикул":null,
            "КатегорияНоменклатуры_Key":null,"ЕдиницаИзмерения_Key":null,"DataVersion":null,"ТипНоменклатуры":"Запас"}
            """;
        _work = _product.Replace(ProductId.ToString("D"), WorkId.ToString("D"), StringComparison.Ordinal)
            .Replace("Запас", "ВидРабот", StringComparison.Ordinal);
        _certificate = tls ? CreateCertificate() : null;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen =>
        {
            if (_certificate is not null) listen.UseHttps(_certificate);
        }));
        _app = builder.Build();
        _app.Run(HandleAsync);
    }

    internal static async Task<OnecSettingsPublication> StartAsync(string name = "Synthetic", bool tls = false)
    {
        var publication = new OnecSettingsPublication(name, tls);
        try
        {
            await publication._app.StartAsync();
            return publication;
        }
        catch
        {
            await publication.DisposeAsync();
            throw;
        }
    }

    private async Task HandleAsync(HttpContext context)
    {
        Interlocked.Increment(ref _requests);
        var path = context.Request.Path.Value!;
        if (!HttpMethods.IsGet(context.Request.Method) || !path.StartsWith(RootPath, StringComparison.Ordinal))
        {
            context.Response.StatusCode = 404;
            return;
        }

        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Login}:{Password}"));
        if (context.Request.Headers.Authorization != expected)
        {
            context.Response.StatusCode = 401;
            return;
        }
        if (RedirectTo is { } location)
        {
            context.Response.Redirect(location);
            return;
        }
        if (path == RootPath + "$metadata")
        {
            context.Response.ContentType = "application/xml";
            var metadata = MissingItemType
                ? _metadata.Replace("Name=\"ТипНоменклатуры\"", "Name=\"СинтетическийТип\"", StringComparison.Ordinal)
                : _metadata;
            await context.Response.WriteAsync(metadata, context.RequestAborted);
            return;
        }
        if (DenyCollection)
        {
            context.Response.StatusCode = 403;
            return;
        }

        if (HoldFullRead && context.Request.Query["$top"] == "50")
        {
            Reading.TrySetResult();
            await Release.Task.WaitAsync(context.RequestAborted);
        }

        context.Response.ContentType = "application/json";
        var firstPage = context.Request.Query["$skip"] == "0";
        const string nomenclature = RootPath + "Catalog_Номенклатура";
        var body = """{"value":[]}""";
        if (!Empty)
        {
            if (firstPage && path == nomenclature)
            {
                var selection = context.Request.Query["$filter"].ToString().Contains("'ВидРабот'", StringComparison.Ordinal)
                    ? _work : _product;
                body = $$"""{"value":[{{selection}}]}""";
            }
            else if (path == $"{nomenclature}(guid'{ProductId:D}')")
                body = _product;
            else if (path == $"{nomenclature}(guid'{WorkId:D}')")
                body = _work;
        }
        await context.Response.WriteAsync(body, context.RequestAborted);
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=onec-settings-test", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
    }

    public async ValueTask DisposeAsync()
    {
        Release.TrySetResult();
        await _app.DisposeAsync();
        _certificate?.Dispose();
    }
}
