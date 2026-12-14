using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Naveego.Sdk.Plugins;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PluginHubspot.API.Factory;
using PluginHubspot.API.Utility;
using PluginHubspot.Helper;
using Xunit;

namespace PluginHubspotTest.API
{
    /// <summary>
    /// Offline tests for the 431 (Request Header Fields Too Large) causes: the Accept header growing on
    /// the shared HttpClient, and every schema property being sent in the read URL.
    /// </summary>
    public class RequestSizeTest
    {
        private class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _respond;
            public List<(HttpRequestMessage Request, string Body)> Requests { get; } =
                new List<(HttpRequestMessage, string)>();

            public FakeHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond)
            {
                _respond = respond;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync();
                Requests.Add((request, body));
                return _respond(request, body);
            }
        }

        private static HttpResponseMessage Json(object body) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json")
        };

        private static IEnumerable<string> SentAcceptValues(HttpClient client, HttpRequestMessage request) =>
            client.DefaultRequestHeaders.Accept.Concat(request.Headers.Accept).Select(a => a.ToString());

        private static Schema ContactsSchema(int propertyCount)
        {
            var schema = new Schema { Id = "AllContacts" };
            for (var i = 0; i < propertyCount; i++)
            {
                schema.Properties.Add(new Property { Id = $"custom_property_number_{i:D4}" });
            }

            return schema;
        }

        [Fact]
        public async Task AcceptHeaderDoesNotGrowAcrossConnects()
        {
            var handler = new FakeHandler((req, body) => Json(new { }));
            var httpClient = new HttpClient(handler);
            var settings = new Settings { ApiKey = "test" };

            // every Connect creates a new ApiClient on the same HttpClient
            for (var i = 0; i < 50; i++)
            {
                await new ApiClient(httpClient, settings).GetAsync("/crm/v3/objects/contacts");
            }

            foreach (var (request, _) in handler.Requests)
            {
                Assert.Equal(new[] { "application/json" }, SentAcceptValues(httpClient, request));
            }
        }

        [Fact]
        public async Task AcceptHeaderDoesNotGrowAcrossTokenRefreshes()
        {
            var handler = new FakeHandler((req, body) => req.RequestUri!.AbsolutePath == "/oauth/v1/token"
                // expires_in 0 forces a refresh before every request
                ? Json(new { access_token = "token", refresh_token = "refresh", expires_in = 0 })
                : Json(new { }));
            var httpClient = new HttpClient(handler);
            var apiClient = new ApiClient(httpClient, new Settings
            {
                ClientId = "id", ClientSecret = "secret", RefreshToken = "refresh", RedirectUri = "https://x"
            });

            for (var i = 0; i < 50; i++)
            {
                await apiClient.GetAsync("/crm/v3/objects/contacts");
            }

            Assert.Equal(100, handler.Requests.Count);
            Assert.Equal(50, handler.Requests.Count(r => r.Request.RequestUri!.AbsolutePath == "/oauth/v1/token"));
            foreach (var (request, _) in handler.Requests)
            {
                Assert.Equal(new[] { "application/json" }, SentAcceptValues(httpClient, request));
            }
        }

        [Fact]
        public async Task ReadWithFewPropertiesUsesSingleGet()
        {
            var handler = new FakeHandler((req, body) => Json(new
            {
                results = new[] { new { id = "1", properties = new { firstname = "Maria", city = (string?) null } } }
            }));
            var apiClient = new ApiClient(new HttpClient(handler), new Settings { ApiKey = "test" });
            var schema = new Schema { Id = "AllContacts" };
            schema.Properties.Add(new Property { Id = "firstname" });
            schema.Properties.Add(new Property { Id = "city" });

            var records = await EndpointHelper.GetEndpointForId("AllContacts")!
                .ReadRecordsAsync(apiClient, schema).ToListAsync();

            var request = Assert.Single(handler.Requests).Request;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Contains("properties=firstname%2ccity", request.RequestUri!.Query, StringComparison.OrdinalIgnoreCase);

            var record = JsonConvert.DeserializeObject<Dictionary<string, object>>(Assert.Single(records).DataJson);
            Assert.Equal("Maria", record["firstname"]);
            Assert.Equal("", record["city"]);
        }

        [Fact]
        public async Task ReadWithManyPropertiesUsesBatchReadAndKeepsUrlShort()
        {
            var schema = ContactsSchema(1500);
            Assert.True(string.Join(",", schema.Properties.Select(p => p.Id)).Length >
                        Endpoint.MaxPropertiesQueryLength);

            var handler = new FakeHandler((req, body) =>
            {
                if (req.Method == HttpMethod.Get)
                {
                    // two list pages of ids: 1,2 then 3
                    var isSecondPage = req.RequestUri!.Query.Contains("after=page2");
                    return Json(new
                    {
                        results = (isSecondPage ? new[] { "3" } : new[] { "1", "2" })
                            .Select(id => new { id, properties = new { hs_object_id = id } }),
                        paging = isSecondPage ? null : new { next = new { after = "page2" } }
                    });
                }

                // batch/read: echo the requested ids in reverse order, with one value per object,
                // and drop id 2 as if it were deleted between the list and the batch read
                var ids = JObject.Parse(body)["inputs"]!.Select(i => i["id"]!.ToString()).ToList();
                return Json(new
                {
                    status = "COMPLETE",
                    results = ids.Where(id => id != "2").Reverse()
                        .Select(id => new { id, properties = new { custom_property_number_0000 = $"value-{id}" } })
                });
            });
            var apiClient = new ApiClient(new HttpClient(handler), new Settings { ApiKey = "test" });

            var records = await EndpointHelper.GetEndpointForId("AllContacts")!
                .ReadRecordsAsync(apiClient, schema).ToListAsync();

            // no request URL carries the property list
            foreach (var (request, _) in handler.Requests)
            {
                Assert.DoesNotContain("properties=", request.RequestUri!.Query);
                Assert.True(request.RequestUri.AbsoluteUri.Length < 300, request.RequestUri.AbsoluteUri);
            }

            // list, batch read, list, batch read
            Assert.Equal(new[] { "GET", "POST", "GET", "POST" },
                handler.Requests.Select(r => r.Request.Method.Method));

            var batchRequests = handler.Requests.Where(r => r.Request.Method == HttpMethod.Post).ToList();
            Assert.All(batchRequests,
                r => Assert.Equal("/crm/v3/objects/contacts/batch/read", r.Request.RequestUri!.AbsolutePath));
            var firstBody = JObject.Parse(batchRequests[0].Body);
            Assert.Equal(1500, firstBody["properties"]!.Count());
            Assert.Equal(new[] { "1", "2" }, firstBody["inputs"]!.Select(i => i["id"]!.ToString()));

            // records come back in list order, without the object batch/read did not return
            var values = records
                .Select(r => JsonConvert.DeserializeObject<Dictionary<string, object>>(r.DataJson))
                .Select(r => r["custom_property_number_0000"].ToString());
            Assert.Equal(new[] { "value-1", "value-3" }, values);
        }

        [Fact]
        public async Task ReadErrorIncludesStatusAndBody()
        {
            var handler = new FakeHandler((req, body) =>
                new HttpResponseMessage((HttpStatusCode) 431)
                {
                    Content = new StringContent("{\"message\":\"too large\"}")
                });
            var apiClient = new ApiClient(new HttpClient(handler), new Settings { ApiKey = "test" });

            var e = await Assert.ThrowsAsync<HttpRequestException>(async () =>
                await EndpointHelper.GetEndpointForId("AllContacts")!
                    .ReadRecordsAsync(apiClient, ContactsSchema(2)).ToListAsync());

            Assert.Contains("431", e.Message);
            Assert.Contains("too large", e.Message);
        }
    }
}
