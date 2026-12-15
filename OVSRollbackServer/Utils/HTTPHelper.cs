using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using OVS.Rollback.Configuration;
using OVS.Rollback.Core;
using OVS.Rollback.Models;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using OVS.Rollback.Utils;
using static OVS.Rollback.Core.Constants;
using static OVS.Rollback.Core.LoggerTemplates;
using OVS.Rollback.Common;

namespace OVS.Rollback.Utils
{
    internal class HTTPHelper
    {
        private HttpClient _httpClient => Singletons.SharedHTTPClient;
        //private readonly ILogger _logger = Utilities.NewLogger<HTTPHelper>();
        private readonly ILogger<HTTPHelper> _logger;
        private string? _baseURL;
        private static readonly string LogPrefix = Utilities.GetLogPrefix<HTTPHelper>();

        protected internal ILogger Logger { get => _logger; }
        public string BaseUrl
        {
            get {
                _baseURL ??= Utilities.GetBaseUrlFromEnv(Logger);
                return _baseURL;
            }
        }
        public bool IsOVS { get; private set; }
        public bool IsMVSI { get; private set; }

        public string RegisterPath { get => IsOVS ? Endpoints.OVSRegister : Endpoints.MVSIRegister; }

        public string RegisterURL { get => BaseUrl + RegisterPath; }

        public string EndMatchPath { get => IsOVS ? Endpoints.OVSEndMatch : Endpoints.MVSIEndMatch; }

        public string EndMatchURL { get => BaseUrl + EndMatchPath; }

        public string MatchStatusPath { get => Endpoints.OVSMatchStatus; }
        public string MatchStatusURL { get => BaseUrl + MatchStatusPath; }

        private ServerConfiguration Config { get => Singletons.Config; }

        private string parsedMatchUpdateKey { get => Config.Server.MatchUpdateKey ?? "MisconfiguredMatchUpdateKey"; }

        public bool BeVerbose { get => Config.Server.VerboseLogging; }


        public HTTPHelper(ILogger<HTTPHelper> logger)
        {
            //_httpClient = Singletons.SharedHTTPClient;
            _logger = logger;
            Init();
        }
        public HTTPHelper()
        {
            //_httpClient = Singletons.SharedHTTPClient;
            _logger = Utilities.NewLogger<HTTPHelper>();
            Init();
        }

        //public HTTPHelper(ILogger logger)
        //{
        //    _httpClient = Singletons.SharedHTTPClient;
        //    _logger = (ILogger<HTTPHelper>)logger;
        //    Init();
        //}

        //public HTTPHelper(HttpClient httpClient)
        //{
        //    _httpClient ??= Singletons.SharedHTTPClient;
        //    _logger = Utilities.NewLogger<HTTPHelper>();
        //    Init();
        //}

        //public HTTPHelper(ILogger logger, HttpClient httpClient)
        //{
        //    _httpClient ??= Singletons.SharedHTTPClient;
        //    _logger = (ILogger<HTTPHelper>)logger;
        //    Init();
        //}

        private void Init()
        {
            _baseURL = Utilities.GetBaseUrlFromEnv(Logger);
            IsOVS = Utilities.IsOVS;
            IsMVSI = Utilities.IsMVSI;
        }

        public async Task<HttpResponseMessage> PostJsonAsync(string url, object data, Dictionary<string, string>? headers = null)
        {
            HttpResponseMessage response;
            Dictionary<string, string> requestHeaders = headers ?? new Dictionary<string, string>();

            if (!requestHeaders.ContainsKey("MatchUpdateKey"))
            {
                requestHeaders.Add("MatchUpdateKey", parsedMatchUpdateKey);
            }
            else if (requestHeaders["MatchUpdateKey"].StringIsNullOrWhiteSpace)
            {
                requestHeaders["MatchUpdateKey"] = parsedMatchUpdateKey;
            }

            try
            {
                // GetType() + context overload keeps polymorphic callers (RegisterPayload,
                // MatchStatus via IMatchStatus) serializing their runtime type — the runtime
                // type must be registered on OVSJsonContext.
                string json = JsonSerializer.Serialize(data, data.GetType(), OVSJsonContext.Default);
                string jsonAsB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
                var contentHash = Utilities.CreateHMAC<string>(parsedMatchUpdateKey, jsonAsB64, HMACType.Hexlower);
                requestHeaders.Add("BodyAsBase64", jsonAsB64);
                //requestHeaders["MatchUpdateKey"] = contentHash;
                requestHeaders["MatchUpdateKey"] = parsedMatchUpdateKey.ToString();

                var content = new StringContent(json, Encoding.UTF8, "application/json");

                foreach (var header in requestHeaders)
                {
                    content.Headers.Add(header.Key, header.Value);
                }

                if (BeVerbose)
                {
                    _logger.LogInformation("{LogPrefix} Sending POST request to {Url} with HMAC hash: {hash} and payload: {Payload}", LogPrefix, url, contentHash, json);
                }
                response = await _httpClient.PostAsync(url, content);

                if (null != response && BeVerbose)
                {
                    _logger.LogInformation("{LogPrefix} Received response with status code: {StatusCode}", LogPrefix, response.StatusCode);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{LogPrefix} Error sending POST request to {Url}: {Message}", LogPrefix, url, ex.Message);
                throw;
            }

            return response ?? throw new Exception($"Failed to receive a response from POST request to {url}");
        }

        public async Task<string> PostJsonAsync(string url, object data, Dictionary<string, string>? headers = null, bool? returnBody = false)
        {
            Dictionary<string, string> requestHeaders = headers ?? new Dictionary<string, string>();

            if (!requestHeaders.ContainsKey("MatchUpdateKey"))
            {
                requestHeaders.Add("MatchUpdateKey", parsedMatchUpdateKey);
            }
            else if (requestHeaders["MatchUpdateKey"].StringIsNullOrWhiteSpace)
            {
                requestHeaders["MatchUpdateKey"] = parsedMatchUpdateKey;
            }

            try
            {
                var response = await PostJsonAsync(url, data, requestHeaders);
                var body = await response.Content.ReadAsStringAsync() ?? string.Empty;
                return body;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{LogPrefix} Error sending POST request to {Url}: {Message}", LogPrefix, url, ex.Message);
                throw;
            }
        }

        protected internal async Task<OVSMatchConfig?> FetchMatchConfigAsync(string matchId, string key)
        {
            try
            {
                var body = await PostJsonAsync(
                    url: RegisterURL,
                    data: new RegisterPayload {
                        MatchId = matchId,
                        Key = key
                    },
                    returnBody: true);
                if (string.IsNullOrWhiteSpace(body))
                {
                    // An empty answer is what a server that does not know the match sends (seen when a node asked the
                    // wrong instance, 2026-10-03); say so instead of letting the JSON reader throw at byte 0.
                    _logger.LogError("{LogPrefix} FetchMatchConfigAsync: empty answer from {Url} for match {MatchId}; does that server know this match?", LogPrefix, RegisterURL, matchId);
                    return null;
                }
                return JsonSerializer.Deserialize(body, OVSJsonContext.Default.OVSMatchConfig);
            }
            catch (Exception ex)
            {
                Log.FetchConfigFailed(_logger, matchId, ex);
                return null;
            }
        }

        /// <summary>
        /// The /ovs_register answer for a match as sent, with its X-OVS-Signature header (null when there is none), for
        /// a caller that checks the signature before trusting the body (the P2P node). Null when the request failed.
        /// </summary>
        protected internal async Task<(byte[] Body, string? Signature)?> FetchSignedMatchConfigAsync(string matchId, string key)
        {
            try
            {
                using var response = await PostJsonAsync(RegisterURL, new RegisterPayload { MatchId = matchId, Key = key }, headers: new Dictionary<string, string>());
                byte[] body = await response.Content.ReadAsByteArrayAsync();
                string? signature = response.Headers.TryGetValues(Constants.SignatureHeader, out var values) ? values.FirstOrDefault() : null;
                return (body, signature);
            }
            catch (Exception ex)
            {
                Log.FetchConfigFailed(_logger, matchId, ex);
                return null;
            }
        }

        /// <summary>
        /// The end-of-match body: {matchId, key}, and calledOff true only when <paramref name="calledOff"/> (a match the
        /// rollback nodes called off, which the server voids).
        /// </summary>
        internal static object EndMatchBody(string matchId, string key, bool calledOff) => calledOff
            ? new EndMatchPayload { MatchId = matchId, Key = key, CalledOff = true }
            : new RegisterPayload { MatchId = matchId, Key = key };

        protected internal async Task SendEndMatchAsync(string matchId, string key, bool calledOff = false)
        {
            try
            {
                await PostJsonAsync(
                    url: EndMatchURL,
                    data: EndMatchBody(matchId, key, calledOff),
                    returnBody: false);

                Log.MatchEnded(_logger, matchId, EndMatchURL);
            }
            catch (Exception ex)
            {
                Log.EndMatchFailed(_logger, EndMatchURL, ex);
            }
        }

        /// <summary>
        /// POST <see cref="Endpoints.OVSMatchStarted"/> or <see cref="Endpoints.OVSP2PReady"/>: match id and key, checked
        /// by the match key alone, which is what a P2P node holds. Failures are logged, never thrown.
        /// </summary>
        /// <summary>As <see cref="PostMatchKeyedAsync"/>, returning the response body (empty on failure).</summary>
        protected internal async Task<string> PostMatchKeyedForBodyAsync(string path, string matchId, string key)
        {
            string url = BaseUrl + path;
            try
            {
                return await PostJsonAsync(url: url, data: new RegisterPayload { MatchId = matchId, Key = key }, returnBody: true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{LogPrefix} POST {Url} for match {MatchId} failed: {Message}", LogPrefix, url, matchId, ex.Message);
                return "";
            }
        }

        protected internal async Task PostMatchKeyedAsync(string path, string matchId, string key)
        {
            string url = BaseUrl + path;
            try
            {
                await PostJsonAsync(url: url, data: new RegisterPayload { MatchId = matchId, Key = key }, returnBody: false);
                _logger.LogInformation("{LogPrefix} Posted {Path} for match {MatchId}", LogPrefix, path, matchId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{LogPrefix} POST {Url} for match {MatchId} failed: {Message}", LogPrefix, url, matchId, ex.Message);
            }
        }

        protected internal async Task<MatchStatusResponse?> SendMatchStatus(StatusEventArgs matchStatus)
        {
            var payload = matchStatus.StatusObject;

            try
            {
                var body = await PostJsonAsync(
                    url: MatchStatusURL,
                    data: payload,
                    returnBody: true);

                return JsonSerializer.Deserialize(body, OVSJsonContext.Default.MatchStatusResponse);
            }
            catch (Exception ex)
            {
                Log.SendMatchStatusFailed(_logger, matchStatus.StatusObject.Event, matchStatus.StatusObject.MatchId, ex);
                return null;
            }
        }
    }
}
