using Newtonsoft.Json;
using System.Net.Http;

namespace Vpet.Plugin.CustomTTS.Core.Providers
{
    /// <summary>
    /// Free TTS 实现 (POST API 格式)
    /// 配置从服务器动态获取
    /// </summary>
    public class FreeTTSCore : TTSCoreBase
    {
        public override string Name => "Free";

        private string _apiKey;
        private string _apiUrl;
        private string _model;
        private string _textLanguage;

        public FreeTTSCore(Setting settings) : base(settings)
        {
            LoadConfig();
            _textLanguage = settings.Free?.TextLanguage ?? "auto";
        }

        /// <summary>
        /// 更新语言设置
        /// </summary>
        public void UpdateLanguage(string language)
        {
            _textLanguage = language ?? "auto";
        }

        /// <summary>
        /// 重新加载配置。
        /// 配置文件由后台异步下载（不阻塞插件启动），下载完成后调用此方法热更新，
        /// 避免首次安装时需要重启才能使用 Free TTS。
        /// </summary>
        public void ReloadConfig()
        {
            LoadConfig();
        }

        private bool HasConfig => !string.IsNullOrEmpty(_apiUrl) && !string.IsNullOrEmpty(_apiKey);

        /// <summary>请求时配置还没下好，最多等这么久。语音要和气泡对齐，不能等太长。</summary>
        private static readonly TimeSpan ConfigDownloadWait = TimeSpan.FromSeconds(10);

        private void LoadConfig()
        {
            // 每句语音前都会调，只在内容变化时记日志
            var hadConfig = HasConfig;
            var oldKey = _apiKey;
            var oldUrl = _apiUrl;
            try
            {
                var config = FreeConfigManager.GetTTSConfig();
                if (config is not null)
                {
                    _apiKey = DecodeString(config["API_KEY"]?.ToString() ?? "");
                    _apiUrl = DecodeString(config["API_URL"]?.ToString() ?? "");
                    _model = config["Model"]?.ToString() ?? "";
                    if (_apiKey != oldKey || _apiUrl != oldUrl)
                        LogMessage(hadConfig ? "FreeTTSCore: 配置已更新" : "FreeTTSCore: 配置加载成功");
                }
                else
                {
                    if (hadConfig || oldKey is null)
                        LogMessage("FreeTTSCore: 配置文件不存在（可能仍在下载，发请求时会再读一次）");
                    _apiKey = "";
                    _apiUrl = "";
                    _model = "";
                }
            }
            catch (Exception ex)
            {
                LogMessage($"FreeTTSCore: 加载配置失败: {ex.Message}");
                _apiKey = "";
                _apiUrl = "";
                _model = "";
            }
        }

        /// <summary>
        /// 每句语音前从磁盘重读配置：VPetLLM 每 5 分钟会刷新同一目录下的这份配置（服务端换密钥时），
        /// 以前这里只在构造和启动下载完成时各读一次，之后的变化都要重启才生效。
        /// 磁盘上没有就发起（或复用）一次下载，等它结束再读。
        /// </summary>
        private async Task<bool> EnsureConfigLoadedAsync()
        {
            LoadConfig();
            if (HasConfig) return true;

            var download = FreeConfigManager.RequestDownload();
            if (!download.IsCompleted)
            {
                LogMessage("TTS (Free): 配置仍在下载，等待完成");
                await Task.WhenAny(download, Task.Delay(ConfigDownloadWait)).ConfigureAwait(false);
            }

            LoadConfig();
            return HasConfig;
        }

        public override async Task<byte[]> GenerateAudioAsync(string text)
        {
            try
            {
                if (!await EnsureConfigLoadedAsync().ConfigureAwait(false))
                    throw new InvalidOperationException("Free TTS 配置下载失败，请检查网络连接后再试");

                // 先探一次 /health。服务器下线时这里几百毫秒就返回，
                // 而不是让下面那个 30 秒超时的请求把说话动画一起拖住。
                var (healthy, reason) = await FreeServiceHealthCheck
                    .IsHealthyAsync(_apiUrl, GetProxy(), m => LogMessage($"TTS (Free): {m}"))
                    .ConfigureAwait(false);
                if (!healthy)
                    throw new InvalidOperationException($"Free TTS {reason}，已跳过本次语音");

                LogMessage($"TTS (Free): 发送请求，文本长度: {text.Length}");

                var requestBody = new
                {
                    text = text,
                    text_lang = _textLanguage,
                    api_key = _apiKey,
                };

                LogMessage($"TTS (Free): 使用语言: {_textLanguage}");

                var json = JsonConvert.SerializeObject(requestBody);
                var content = new StringContent(json, Encoding.UTF8, "application/json");

                var startTime = DateTime.Now;
                using var client = CreateHttpClient();

                // 业务请求原样发出，鉴权头由本 MOD 自带的原生组件补齐
                using var request = new HttpRequestMessage(HttpMethod.Post, _apiUrl)
                {
                    Content = content
                };

                // 官方服务请求：Steam 身份、鉴权头、应用层加解密都由
                // 自带的 VPetLLM.SecureCommunication.dll 处理。
                if (!AuthenticatedServiceTransport.IsAvailable)
                {
                    var unavailable = AuthenticatedServiceTransport.StatusMessage;
                    AuthenticatedServiceTransport.NotifyUnavailableOnce("Free TTS");
                    throw new InvalidOperationException($"Free TTS 鉴权通道不可用：{unavailable}");
                }

                using var response = await AuthenticatedServiceTransport.SendAsync(client, request);
                var elapsed = (DateTime.Now - startTime).TotalSeconds;

                LogMessage($"TTS (Free): 响应接收完成，耗时 {elapsed:F2} 秒, 状态: {response.StatusCode}");

                // 读完整个响应以验证结束帧，错误响应正文也不写入日志。
                var audioData = await response.Content.ReadAsByteArrayAsync();
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"Free TTS 服务错误 HTTP {(int)response.StatusCode} ({response.StatusCode})", null, response.StatusCode);
                if (audioData.Length == 0)
                    throw new InvalidOperationException($"Free TTS 返回空音频 (HTTP {(int)response.StatusCode})");
                LogMessage($"TTS (Free): 音频生成成功，大小: {audioData.Length} bytes");

                // 真实请求成功是最强的可用性证据，立刻抹掉可能存在的误判。
                FreeServiceHealthCheck.ReportOutcome(_apiUrl, true, "服务正常");

                OnAudioGenerated(audioData);
                return audioData;
            }
            catch (Exception ex)
            {
                // 协议校验失败、HTTP 错误和空音频均不能证明主机离线。
                if (ex is TaskCanceledException)
                    FreeServiceHealthCheck.ReportOutcome(_apiUrl, false, "服务无响应");
                else if (ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError })
                    FreeServiceHealthCheck.ReportOutcome(_apiUrl, false, "无法连接到服务");

                LogMessage($"TTS (Free): 生成音频失败: {ex.Message}");
                OnAudioGenerationError(ex.Message);
                throw;
            }
        }

        public override string GetAudioFormat()
        {
            return "wav";
        }

        private string DecodeString(string encodedString)
        {
            try
            {
                if (string.IsNullOrEmpty(encodedString))
                {
                    return "";
                }

                var hexBytes = new byte[encodedString.Length / 2];
                for (int i = 0; i < hexBytes.Length; i++)
                {
                    hexBytes[i] = Convert.ToByte(encodedString.Substring(i * 2, 2), 16);
                }

                var base64String = Encoding.UTF8.GetString(hexBytes);
                var finalBytes = Convert.FromBase64String(base64String);
                var result = Encoding.UTF8.GetString(finalBytes);

                return result;
            }
            catch (Exception)
            {
                return "";
            }
        }

        protected override void LogMessage(string message)
        {
            TTSLogger.Log($"[FreeTTSCore] {DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}");
        }
    }
}
