using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using Microsoft.Build.Framework;

namespace Lumi.Build
{
    // Transport only. Microsoft.Copilot.SDK.targets checks the manifest and SHA-256 before extraction.
    public sealed class DownloadFile : Microsoft.Build.Utilities.Task
    {
        private const int GitHubExpiredAssetToken = 618;

        [Required] public string SourceUrl { get; set; } = "";
        [Required] public string DestinationFolder { get; set; } = "";
        [Required] public string DestinationFileName { get; set; } = "";
        [Required] public int Timeout { get; set; }

        public override bool Execute()
        {
            try
            {
                Download(SourceUrl, Path.Combine(DestinationFolder, DestinationFileName));
                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is OperationCanceledException)
            {
                Log.LogError("Could not download Copilot runtime asset '{0}': {1}", DestinationFileName, ex.Message);
                return false;
            }
        }

        internal void Download(string url, string destination)
        {
            using (var deadline = new CancellationTokenSource(Timeout))
            using (var http = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan })
            {
                var refreshReleaseRedirect = false;
                for (var attempt = 1; ; attempt++)
                {
                    var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    int? status = null;
                    try
                    {
                        // Refresh the original URL, never the expired signed redirect.
                        var requestUrl = refreshReleaseRedirect ? url + "?lumi_retry=" + Guid.NewGuid().ToString("N") : url;
                        using (var response = http.GetAsync(requestUrl, HttpCompletionOption.ResponseHeadersRead, deadline.Token).GetAwaiter().GetResult())
                        {
                            status = (int)response.StatusCode;
                            response.EnsureSuccessStatusCode();
                            using (var input = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                                input.CopyToAsync(output, 81920, deadline.Token).GetAwaiter().GetResult();
                        }
                        File.Move(temporary, destination);
                        return;
                    }
                    catch (HttpRequestException error) when (attempt < 3 && !deadline.IsCancellationRequested
                        && (status == null || status == 408 || status == 429 || status >= 500 && status <= 599
                            || status == GitHubExpiredAssetToken))
                    {
                        refreshReleaseRedirect |= status == GitHubExpiredAssetToken;
                        Log.LogWarning("Copilot download attempt {0}/3 failed: {1} Retrying in {2} seconds{3}.",
                            attempt, error.Message, attempt * 2, refreshReleaseRedirect ? " with a fresh release URL" : "");
                        if (deadline.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(attempt * 2)))
                            deadline.Token.ThrowIfCancellationRequested();
                    }
                    finally
                    {
                        if (File.Exists(temporary))
                            File.Delete(temporary);
                    }
                }
            }
        }
    }
}
