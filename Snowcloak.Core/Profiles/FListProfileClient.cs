using System.Net;

namespace Snowcloak.Core.Profiles;

public static class FListProfileClient
{
    public static async Task<FListProfile> FetchAsync(string profileUrl, CancellationToken cancellationToken)
    {
        var url = FListProfileParser.ProfileUrl(profileUrl);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All };
        using var http = new HttpClient(handler);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Snowcloak-Profile-Importer/1.0");
        try
        {
            return await FetchAsync(http, url, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("F-List did not respond in time. Try again.");
        }
    }

    internal static async Task<FListProfile> FetchAsync(HttpClient http, Uri url, CancellationToken token)
    {
        var html = await FetchPage(http, url, token).ConfigureAwait(false);
        if (FListProfileParser.IsWarning(html)) html = await FetchPage(http, url, token).ConfigureAwait(false);
        return FListProfileParser.Parse(url, html);
    }

    private static async Task<string> FetchPage(HttpClient http, Uri url, CancellationToken token)
    {
        for (var redirects = 0; redirects < 4; redirects++)
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (response.Headers.Location == null) break;
                var target = new Uri(url, response.Headers.Location);
                if (target.Scheme != "https" || !FListProfileParser.IsSite(target) || !target.IsDefaultPort || target.UserInfo.Length != 0)
                    throw new InvalidDataException("F-List redirected outside its public website.");
                url = target;
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"F-List returned HTTP {(int)response.StatusCode}. Try again later.");
            const int maxBytes = 2 * 1024 * 1024;
            if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("The F-List page exceeds 2 MiB.");
            await response.Content.LoadIntoBufferAsync(maxBytes, token).ConfigureAwait(false);
            return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
        throw new InvalidDataException("F-List returned too many redirects.");
    }
}
