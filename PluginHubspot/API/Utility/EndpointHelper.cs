using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Grpc.Core;
using Naveego.Sdk.Logging;
using Naveego.Sdk.Plugins;
using Newtonsoft.Json;
using PluginHubspot.API.Factory;
using PluginHubspot.API.Utility.EndpointHelperEndpoints;
using PluginHubspot.DataContracts;

namespace PluginHubspot.API.Utility
{
    public static class EndpointHelper
    {
        private static readonly Dictionary<string, Endpoint> Endpoints = new Dictionary<string, Endpoint>();

        static EndpointHelper()
        {
            ContactsEndpointHelper.ContactsEndpoints.ToList().ForEach(x => Endpoints.TryAdd(x.Key, x.Value));
            CompaniesEndpointHelper.CompaniesEndpoints.ToList().ForEach(x => Endpoints.TryAdd(x.Key, x.Value));
            DealsEndpointHelper.DealsEndpoints.ToList().ForEach(x => Endpoints.TryAdd(x.Key, x.Value));
            // EngagementsEndpointHelper.EngagementsEndpoints.ToList().ForEach(x => Endpoints.TryAdd(x.Key, x.Value));
            // FeedbackSubmissionsEndpointHelper.FeedbackSubmissionsEndpoints.ToList().ForEach(x => Endpoints.TryAdd(x.Key, x.Value));
            LineItemsEndpointHelper.LineItemsEndpoints.ToList().ForEach(x => Endpoints.TryAdd(x.Key, x.Value));
            ProductsEndpointHelper.ProductsEndpoints.ToList().ForEach(x => Endpoints.TryAdd(x.Key, x.Value));
            TicketsEndpointHelper.TicketsEndpoints.ToList().ForEach(x => Endpoints.TryAdd(x.Key, x.Value));
        }

        public static Dictionary<string, Endpoint> GetAllEndpoints()
        {
            return Endpoints;
        }

        public static Endpoint? GetEndpointForId(string id)
        {
            return Endpoints.TryGetValue(id, out var endpoint) ? endpoint : null;
        }

        public static Endpoint? GetEndpointForSchema(Schema schema)
        {
            var endpointMetaJson = JsonConvert.DeserializeObject<dynamic>(schema.PublisherMetaJson);
            string endpointId = endpointMetaJson.Id;
            if (string.IsNullOrEmpty(endpointId))
            {
                // possibly a custom schema, so contains Hubspot object
                return GetEndpointForCustomSchema(endpointMetaJson.Endpoint.ToString());
            }

            return GetEndpointForId(endpointId);
        }
        
        public static Endpoint? GetEndpointForCustomSchema(string endpoint)
        {
            if (endpoint == Constants.EndpointMemberships)
            {
                return MembershipsEndpointHelper.MembershipsEndpoints.FirstOrDefault(x=> x.Key == "UpsertMemberships").Value ?? null;
            }

            return null;
        }

    }

    public abstract class Endpoint
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string PropertiesPath { get; set; } = "";
        public string BasePath { get; set; } = "";
        public string AllPath { get; set; } = "";
        public string? DetailPath { get; set; }
        public string? DetailPropertyId { get; set; }
        public List<string> PropertyKeys { get; set; } = new List<string>();

        public virtual bool ShouldGetStaticSchema { get; set; } = false;

        protected virtual string WritePathPropertyId { get; set; } = "hs_unique_creation_key";

        protected virtual List<string> RequiredWritePropertyIds { get; set; } = new List<string>
        {
            // "hs_unique_creation_key"
        };

        public List<EndpointActions> SupportedActions { get; set; } = new List<EndpointActions>();

        public virtual Task<Count> GetCountOfRecords(IApiClient apiClient)
        {
            return Task.FromResult(new Count
            {
                Kind = Count.Types.Kind.Unavailable,
            });
        }

        /// <summary>
        /// Longest comma-joined property list sent in the read URL's query string. Above this, the
        /// properties are sent in a POST body via batch/read instead, because a long URL is rejected
        /// by HubSpot (414 URI Too Long / 431 Request Header Fields Too Large). Tested against HubSpot
        /// (Dec 2026): a 6,799 char list was accepted, a 13,523 char list returned 431.
        /// </summary>
        public const int MaxPropertiesQueryLength = 6000;

        /// <summary>
        /// Most object ids accepted by one batch/read request
        /// </summary>
        public const int BatchReadPageSize = 100;

        public virtual async IAsyncEnumerable<Record> ReadRecordsAsync(IApiClient apiClient, Schema schema, bool isDiscoverRead = false)
        {
            var objectPath = $"{BasePath.TrimEnd('/')}/{AllPath.TrimStart('/')}".TrimEnd('/');
            var propertyIds = schema.Properties.Select(p => p.Id).ToList();
            var propertiesQuery = string.Join(",", propertyIds);
            var useBatchRead = propertiesQuery.Length > MaxPropertiesQueryLength;

            if (useBatchRead)
            {
                Logger.Info(
                    $"Schema {schema.Id} has {propertyIds.Count} properties ({propertiesQuery.Length} chars), reading properties with batch/read");
            }

            var after = "";
            bool hasMore;

            do
            {
                // when using batch read, list only ids here: the full property list goes in the batch/read body
                var listPath = useBatchRead
                    ? $"{objectPath}?limit={BatchReadPageSize}"
                    : $"{objectPath}?limit=100&properties={propertiesQuery}";
                if (!string.IsNullOrWhiteSpace(after))
                {
                    listPath += $"&after={after}";
                }

                var response = await apiClient.GetAsync(listPath);
                await EnsureSuccessAsync(response, "read");

                var objectResponseWrapper =
                    JsonConvert.DeserializeObject<ObjectResponseWrapper>(await response.Content.ReadAsStringAsync());

                after = objectResponseWrapper?.Paging?.Next?.After ?? "";
                hasMore = !string.IsNullOrWhiteSpace(after);

                var results = objectResponseWrapper?.Results ?? new List<ObjectResponse>();
                if (results.Count == 0)
                {
                    yield break;
                }

                if (useBatchRead)
                {
                    results = await BatchReadAsync(apiClient, objectPath, results.Select(r => r.Id).ToList(),
                        propertyIds);
                }

                foreach (var objectResponse in results)
                {
                    yield return ToRecord(objectResponse);
                }
            } while (hasMore);
        }

        /// <summary>
        /// Reads the given properties for the given object ids with one POST to batch/read, and returns
        /// the objects in the order of the ids given.
        /// </summary>
        private static async Task<List<ObjectResponse>> BatchReadAsync(IApiClient apiClient, string objectPath,
            List<string> ids, List<string> propertyIds)
        {
            var body = new StringContent(
                JsonConvert.SerializeObject(new
                {
                    properties = propertyIds,
                    inputs = ids.Select(id => new { id })
                }),
                Encoding.UTF8,
                "application/json"
            );

            var response = await apiClient.PostAsync($"{objectPath}/batch/read", body);
            await EnsureSuccessAsync(response, "batch read");

            var batchResponse =
                JsonConvert.DeserializeObject<ObjectResponseWrapper>(await response.Content.ReadAsStringAsync());
            var byId = (batchResponse?.Results ?? new List<ObjectResponse>())
                .Where(r => r.Id != null)
                .GroupBy(r => r.Id)
                .ToDictionary(g => g.Key, g => g.First());

            // batch/read does not guarantee result order, so restore the order of the list page.
            // An object deleted between the list and the batch read is missing from the response: skip it.
            var ordered = new List<ObjectResponse>();
            foreach (var id in ids)
            {
                if (byId.TryGetValue(id, out var objectResponse))
                {
                    ordered.Add(objectResponse);
                }
                else
                {
                    Logger.Info($"Object {id} was listed but not returned by batch/read, skipping it");
                }
            }

            return ordered;
        }

        private static Record ToRecord(ObjectResponse objectResponse)
        {
            var recordMap = new Dictionary<string, object>();

            foreach (var objectProperty in objectResponse.Properties ?? new Dictionary<string, object>())
            {
                recordMap[objectProperty.Key] = objectProperty.Value?.ToString() ?? "";
            }

            return new Record
            {
                Action = Record.Types.Action.Upsert,
                DataJson = JsonConvert.SerializeObject(recordMap)
            };
        }

        private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation)
        {
            if (response.IsSuccessStatusCode)
            {
                return;
            }

            var body = await response.Content.ReadAsStringAsync();
            throw new HttpRequestException(
                $"HubSpot {operation} request failed: {(int) response.StatusCode} ({response.ReasonPhrase}). {body}");
        }

        public virtual async Task<string> WriteRecordAsync(IApiClient apiClient, Schema schema, Record record,
            IServerStreamWriter<RecordAck> responseStream)
        {
             var recordMap = JsonConvert.DeserializeObject<Dictionary<string, object>>(record.DataJson);

            foreach (var requiredPropertyId in RequiredWritePropertyIds)
            {
                if (!recordMap.ContainsKey(requiredPropertyId))
                {
                    var errorMessage = $"Record did not contain required property {requiredPropertyId}";
                    var errorAck = new RecordAck
                    {
                        CorrelationId = record.CorrelationId,
                        Error = errorMessage
                    };
                    await responseStream.WriteAsync(errorAck);

                    return errorMessage;
                }

                if (recordMap.ContainsKey(requiredPropertyId) && recordMap[requiredPropertyId] == null)
                {
                    var errorMessage = $"Required property {requiredPropertyId} was NULL";
                    var errorAck = new RecordAck
                    {
                        CorrelationId = record.CorrelationId,
                        Error = errorMessage
                    };
                    await responseStream.WriteAsync(errorAck);

                    return errorMessage;
                }
            }
            
            var postObject = new Dictionary<string, object>();

            foreach (var property in schema.Properties)
            {
                object value = "";

                var propertyMetaJson = JsonConvert.DeserializeObject<PropertyMetaJson>(property.PublisherMetaJson);
                var readOnlyProperty = propertyMetaJson?.ModificationMetaData?.ReadOnlyValue ?? false;

                if (propertyMetaJson.Calculated || propertyMetaJson.IsKey || readOnlyProperty || !recordMap.ContainsKey(property.Id))
                {
                    continue;
                }
                
                if (recordMap.ContainsKey(property.Id))
                {
                    value = recordMap[property.Id];
                }

                postObject.TryAdd(property.Id, value);
            }

            var postObjectWrapper = new UpsertObjectWrapper
            {
                Properties = postObject
            };

            var objstr = JsonConvert.SerializeObject(postObjectWrapper);

            var json = new StringContent(
                JsonConvert.SerializeObject(postObjectWrapper),
                Encoding.UTF8,
                "application/json"
            );

            HttpResponseMessage response;

            if (!recordMap.ContainsKey(WritePathPropertyId) || recordMap.ContainsKey(WritePathPropertyId) &&
                recordMap[WritePathPropertyId] == null)
            {
                response =
                    await apiClient.PostAsync($"{BasePath.TrimEnd('/')}", json);
            }
            else
            {
                response =
                    await apiClient.PatchAsync($"{BasePath.TrimEnd('/')}/{recordMap[WritePathPropertyId]}", json);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorMessage = await response.Content.ReadAsStringAsync();
                var errorAck = new RecordAck
                {
                    CorrelationId = record.CorrelationId,
                    Error = errorMessage
                };
                await responseStream.WriteAsync(errorAck);

                return errorMessage;
            }

            var ack = new RecordAck
            {
                CorrelationId = record.CorrelationId,
                Error = ""
            };
            await responseStream.WriteAsync(ack);

            return "";
        }

        public virtual Task<Schema> GetStaticSchemaAsync(IApiClient apiClient, Schema schema)
        {
            throw new NotImplementedException();
        }

        public virtual Task<bool> IsCustomProperty(IApiClient apiClient, string propertyId)
        {
            return Task.FromResult(false);
        }

        public Schema.Types.DataFlowDirection GetDataFlowDirection()
        {
            if (CanRead() && CanWrite())
            {
                return Schema.Types.DataFlowDirection.ReadWrite;
            }

            if (CanRead() && !CanWrite())
            {
                return Schema.Types.DataFlowDirection.Read;
            }

            if (!CanRead() && CanWrite())
            {
                return Schema.Types.DataFlowDirection.Write;
            }

            return Schema.Types.DataFlowDirection.Read;
        }


        private bool CanRead()
        {
            return SupportedActions.Contains(EndpointActions.Get);
        }

        private bool CanWrite()
        {
            return SupportedActions.Contains(EndpointActions.Post) ||
                   SupportedActions.Contains(EndpointActions.Put) ||
                   SupportedActions.Contains(EndpointActions.Delete);
        }
    }

    public enum EndpointActions
    {
        Get,
        Post,
        Put,
        Delete
    }
}