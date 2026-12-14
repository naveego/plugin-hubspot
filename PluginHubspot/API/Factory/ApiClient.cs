using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using System.Web;
using Naveego.Sdk.Logging;
using PluginHubspot.API.Utility;
using PluginHubspot.Helper;

namespace PluginHubspot.API.Factory
{
    public class ApiClient: IApiClient
    {
        private IApiAuthenticator Authenticator { get; set; }
        private HttpClient Client { get; set; }
        private Settings Settings { get; set; }

        private const string ApiKeyParam = "hapikey";

        public ApiClient(HttpClient client, Settings settings)
        {
            Authenticator = new ApiAuthenticator(client, settings);
            Client = client;
            Settings = settings;

            // NOTE: do not modify Client.DefaultRequestHeaders here. The HttpClient is shared for the
            // lifetime of the plugin process, so anything added to it accumulates on every Connect.
            // Headers are set per request in SendAsync instead.
        }

        public async Task TestConnection()
        {
            try
            {
                var response = await SendAsync(HttpMethod.Get, Utility.Constants.TestConnectionPath);
                if (!response.IsSuccessStatusCode)
                {
                    throw new Exception(await response.Content.ReadAsStringAsync());
                }
            }
            catch (Exception e)
            {
                Logger.Error(e, e.Message);
                throw;
            }
        }

        public Task<HttpResponseMessage> GetAsync(string path)
        {
            return SendAsync(HttpMethod.Get, path);
        }

        public Task<HttpResponseMessage> PostAsync(string path, StringContent json)
        {
            return SendAsync(HttpMethod.Post, path, json);
        }

        public Task<HttpResponseMessage> PutAsync(string path, StringContent json)
        {
            return SendAsync(HttpMethod.Put, path, json);
        }

        public Task<HttpResponseMessage> PatchAsync(string path, StringContent json)
        {
            return SendAsync(HttpMethod.Patch, path, json);
        }

        public Task<HttpResponseMessage> DeleteAsync(string path)
        {
            return SendAsync(HttpMethod.Delete, path);
        }

        private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null)
        {
            try
            {
                var token = await Authenticator.GetToken();
                var uriBuilder = new UriBuilder($"{Constants.BaseApiUrl.TrimEnd('/')}/{path.TrimStart('/')}");
                var query = HttpUtility.ParseQueryString(uriBuilder.Query);

                if (!string.IsNullOrWhiteSpace(Settings.ApiKey))
                {
                    query[ApiKeyParam] = Settings.ApiKey;
                }
                uriBuilder.Query = query.ToString();

                var request = new HttpRequestMessage
                {
                    Method = method,
                    RequestUri = new Uri(uriBuilder.ToString()),
                    Content = content
                };

                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                if (string.IsNullOrWhiteSpace(Settings.ApiKey))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }

                return await Client.SendAsync(request);
            }
            catch (Exception e)
            {
                Logger.Error(e, e.Message);
                throw;
            }
        }
    }
}
