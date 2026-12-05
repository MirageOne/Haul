using System.Net;
using System.Text;

namespace Haul.Core.Tests;

/// <summary>Answers set addresses (optionally with a Link header to a next page); everything else is 404.</summary>
internal sealed class FakeSite : HttpMessageHandler
{
    private readonly Dictionary<string, (HttpStatusCode Status, string Body, string Type, string? Next)> _answers = [];

    public List<string> Requests { get; } = [];

    public void Json(string url, string json, string? next = null) => Add(url, HttpStatusCode.OK, json, "application/json", next);

    public void Add(string url, HttpStatusCode status, string body, string type, string? next = null) =>
        _answers[new Uri(url).AbsoluteUri] = (status, body, type, next);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add($"{request.Method} {request.RequestUri!.AbsoluteUri}");
        if (!_answers.TryGetValue(request.RequestUri!.AbsoluteUri, out var answer))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"404 Not Found"}""") });
        }

        var response = new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body, Encoding.UTF8, answer.Type) };
        if (answer.Next is not null)
        {
            response.Headers.TryAddWithoutValidation("Link", $"<{answer.Next}>; rel=\"next\"");
        }
        return Task.FromResult(response);
    }
}
