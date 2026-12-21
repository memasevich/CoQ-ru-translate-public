using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEngine;
using XRL.UI;

namespace RussianLocalization
{
    /// <summary>
    /// Информация о найденном релизе на GitHub.
    /// </summary>
    public sealed class ReleaseInfo
    {
        public string TagName { get; set; } = string.Empty;
        public Version Version { get; set; } = new Version(0, 0, 0);
        public string Title { get; set; } = string.Empty;
        public string Changelog { get; set; } = string.Empty;
        public string DownloadUrl { get; set; } = string.Empty;
        public long AssetSizeBytes { get; set; } = 0;
    }

    /// <summary>
    /// Внутриигровой сервис автообновления русской локализации Caves of Qud.
    /// Работает полностью асинхронно, не блокирует загрузку игры и UI.
    /// </summary>
    public static class UpdateService
    {
        private const string RepoOwner = "memasevich";
        private const string RepoName = "CoQ-ru-translate-public";
        private const string ApiLatestReleaseUrl = "https://api.github.com/repos/" + RepoOwner + "/" + RepoName + "/releases/latest";
        private const string UserAgent = "CavesOfQud-RussianLocalization-Updater";
        // Private QA opt-out, exact marker under this registered mod only.
        // No marker => updater behavior is unchanged. Never ship the marker in a public release.
        internal const string QaHoldToken = "SOL-QA:86ab5e59005d0d0d43eb11fb6cb27d5bf158635c:7e04d299f2d45cf68df6fe27e5e75da4bac4fe0ee27a8cabe8679f46235cc0f2";
        internal static bool QaHoldMarkerMatches(string content) {return String.Equals(content==null?null:content.Trim(),QaHoldToken,StringComparison.Ordinal);}
        internal static bool ReadQaHold(bool registered, Func<string> read) {return registered && read!=null && QaHoldMarkerMatches(read());}
        private static bool _qaHoldLogged;
        private static bool SkipPrivateQaUpdate() {
            try {
                var self=XRL.ModManager.GetMod(typeof(UpdateService).Assembly);
                bool registered=self!=null && System.Object.ReferenceEquals(self.Assembly,typeof(UpdateService).Assembly) && !String.IsNullOrEmpty(self.Path);
                bool held=ReadQaHold(registered,delegate {
                    var f=new FileInfo(Path.Combine(self.Path,".sol-qa-updater-hold.txt"));
                    return f.Exists && f.Length<=1024 ? File.ReadAllText(f.FullName) : null;
                });
                if(!held)return false;
                LastStatusMessage="Private QA package: updater skipped by exact local hold marker.";
                IsCheckCompleted=true;
                if(!_qaHoldLogged){_qaHoldLogged=true;TranslationEngine.LogInfo("[UpdateService] "+LastStatusMessage);}
                return true;
            }catch{return false;}
        }


        private const string PrefKeyLastCheckTime = "RuMod_LastUpdateCheckUtcTicks";
        private const string PrefKeySnoozedPrefix = "RuMod_UpdateSnoozed_";
        private static readonly TimeSpan MinCheckInterval = TimeSpan.FromSeconds(60);

        private static readonly object SyncLock = new object();
        private static bool _checkStarted = false;
        private static bool _checkInProgress = false;

        public static bool IsCheckCompleted { get; private set; } = false;
        public static bool IsUpdateAvailable { get; private set; } = false;
        public static ReleaseInfo AvailableRelease { get; private set; } = null;
        public static bool PromptShownThisSession { get; set; } = false;
        public static bool IsDownloading { get; private set; } = false;
        public static string LastStatusMessage { get; private set; } = string.Empty;
        private static volatile string _pendingNotification = null;

        // F11 ручной триггер
        private const int VK_F11 = 0x7A;
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);
        private static bool _f11WasPressed = false;

        private sealed class TimeoutWebClient : WebClient
        {
            private readonly int _timeoutMs;

            public TimeoutWebClient(int timeoutMs)
            {
                _timeoutMs = timeoutMs;
            }

            protected override WebRequest GetWebRequest(Uri address)
            {
                WebRequest request = base.GetWebRequest(address);
                if (request != null)
                {
                    request.Timeout = _timeoutMs;
                }
                return request;
            }
        }

        /// <summary>
        /// Определяет, запущен ли данный экземпляр мода из Steam Workshop.
        /// Для версий из Мастерской Steam обновление управляется клиентом Steam,
        /// поэтому внутренний автоапдейтер GitHub отключается.
        /// </summary>
        public static bool IsSteamWorkshopInstall()
        {
            try
            {
                var mod = XRL.ModManager.GetMod(typeof(UpdateService).Assembly);
                if (mod != null)
                {
                    if (mod.Source == XRL.ModSource.Steam)
                    {
                        return true;
                    }
                    if (!string.IsNullOrEmpty(mod.Path))
                    {
                        string norm = mod.Path.Replace('\\', '/').ToLowerInvariant();
                        if (norm.Contains("/workshop/") || norm.Contains("/333640/"))
                        {
                            return true;
                        }
                    }
                }

                string cachedPath = TranslationEngine.CachedModPath;
                if (!string.IsNullOrEmpty(cachedPath))
                {
                    string norm = cachedPath.Replace('\\', '/').ToLowerInvariant();
                    if (norm.Contains("/workshop/") || norm.Contains("/333640/"))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning("[UpdateService] Ошибка при проверке источника мода: " + ex.Message);
            }
            return false;
        }

        /// <summary>
        /// Запускает фоновую проверку при старте мода.
        /// </summary>
        public static void StartBackgroundCheck()
        {
            if (SkipPrivateQaUpdate()) return;
            if (_checkStarted) return;
            _checkStarted = true;

            if (IsSteamWorkshopInstall())
            {
                LastStatusMessage = "Мод запущен из Steam Workshop. Автообновления через GitHub отключены (управляется Steam).";
                TranslationEngine.LogInfo("[UpdateService] " + LastStatusMessage);
                return;
            }

            StartPeriodicCheckAsync();
        }

        /// <summary>
        /// Вызывается из хука главного меню Qud.UI.MainMenu.Update (MainMenu_Update_Postfix).
        /// </summary>
        public static void OnMainMenuUpdate(object mainMenuInstance)
        {
            if (SkipPrivateQaUpdate()) return;
            try
            {
                bool isWorkshop = IsSteamWorkshopInstall();

                // Проверка нажатия F11 для ручной проверки
                bool f11Down = (GetAsyncKeyState(VK_F11) & 0x8000) != 0;
                if (f11Down && !_f11WasPressed)
                {
                    if (isWorkshop)
                    {
                        ShowInGameNotification("Мод установлен через Steam Workshop — обновления загружаются автоматически клиентом Steam.");
                    }
                    else
                    {
                        CheckForUpdates(manual: true);
                    }
                }
                _f11WasPressed = f11Down;

                TryShowPendingNotification();

                if (isWorkshop) return;

                // Запуск автоматической проверки один раз при запуске игры
                if (!_checkStarted)
                {
                    StartBackgroundCheck();
                }

                // Если обновление найдено и еще не предлагалось в этой сессии
                if (IsUpdateAvailable && AvailableRelease != null && !PromptShownThisSession && !IsDownloading)
                {
                    TryShowAutoUpdatePrompt();
                }
            }
            catch (Exception ex)
            {
                TranslationEngine.LogError("[UpdateService] Ошибка в OnMainMenuUpdate: " + ex.Message);
            }
        }

        /// <summary>
        /// Запускает проверку обновлений (автоматически или вручную).
        /// </summary>
        public static void CheckForUpdates(bool manual)
        {
            if (SkipPrivateQaUpdate()) return;
            Task.Run(() =>
            {
                PerformCheck(manual);
            });
        }

        private static void StartPeriodicCheckAsync()
        {
            // Проверяем, не проверяли ли мы недавно (для экономии трафика и GitHub Rate Limit)
            try
            {
                string storedTicksStr = PlayerPrefs.GetString(PrefKeyLastCheckTime, "0");
                if (long.TryParse(storedTicksStr, out long storedTicks) && storedTicks > 0)
                {
                    DateTime lastCheck = new DateTime(storedTicks, DateTimeKind.Utc);
                    if (DateTime.UtcNow - lastCheck < MinCheckInterval)
                    {
                        LastStatusMessage = "Недавняя проверка была выполнена менее 2 часов назад.";
                        return;
                    }
                }
            }
            catch
            {
                // Игнорируем ошибки доступа к PlayerPrefs
            }

            CheckForUpdates(manual: false);
        }

        private static void PerformCheck(bool manual)
        {
            if (SkipPrivateQaUpdate()) return;
            lock (SyncLock)
            {
                if (_checkInProgress) return;
                _checkInProgress = true;
            }

            try
            {
                LastStatusMessage = "Проверка обновлений на GitHub...";
                TranslationEngine.LogInfo("[UpdateService] " + LastStatusMessage);

                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                }
                catch { }

                using (var client = new TimeoutWebClient(5000))
                {
                    client.Headers[HttpRequestHeader.UserAgent] = UserAgent;
                    client.Headers[HttpRequestHeader.Accept] = "application/vnd.github.v3+json";

                    string json;
                    try
                    {
                        json = client.DownloadString(ApiLatestReleaseUrl);
                    }
                    catch (WebException webEx)
                    {
                        LastStatusMessage = "Ошибка ответа GitHub: " + webEx.Message;
                        UnityEngine.Debug.LogWarning("[UpdateService] " + LastStatusMessage);
                        if (manual)
                        {
                            ShowInGameNotification("Не удалось проверить обновления: " + webEx.Message);
                        }
                        return;
                    }

                    ReleaseInfo release = ParseReleaseJson(json);
                    if (release == null)
                    {
                        LastStatusMessage = "Не удалось распарсить данные релиза GitHub.";
                        UnityEngine.Debug.LogWarning("[UpdateService] " + LastStatusMessage);
                        return;
                    }

                    Version currentVersion = GetCurrentInstalledVersion();
                    TranslationEngine.LogInfo("[UpdateService] Установлена версия: " + currentVersion + ", на GitHub доступна: " + release.Version);

                    // Сохраняем время успешной проверки
                    try
                    {
                        PlayerPrefs.SetString(PrefKeyLastCheckTime, DateTime.UtcNow.Ticks.ToString());
                        PlayerPrefs.Save();
                    }
                    catch { }

                    if (release.Version > currentVersion)
                    {
                        AvailableRelease = release;
                        IsUpdateAvailable = true;
                        LastStatusMessage = "Доступно обновление: " + release.TagName;
                        TranslationEngine.LogInfo("[UpdateService] " + LastStatusMessage);

                        if (manual)
                        {
                            PromptShownThisSession = false; // Принудительно показать окно по F11
                        }
                    }
                    else
                    {
                        IsUpdateAvailable = false;
                        AvailableRelease = null;
                        LastStatusMessage = "Установлена самая актуальная версия.";
                        TranslationEngine.LogInfo("[UpdateService] " + LastStatusMessage);

                        if (manual)
                        {
                            ShowInGameNotification("У вас установлена актуальная версия русификатора (" + currentVersion + ").");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LastStatusMessage = "Ошибка соединения: " + ex.Message;
                UnityEngine.Debug.LogWarning("[UpdateService] Ошибка при проверке GitHub: " + ex.Message);
                if (manual)
                {
                    ShowInGameNotification("Ошибка при проверке обновлений: " + ex.Message);
                }
            }
            finally
            {
                lock (SyncLock)
                {
                    _checkInProgress = false;
                    IsCheckCompleted = true;
                }
            }
        }

        private static ReleaseInfo ParseReleaseJson(string json)
        {
            try
            {
                JObject root = JObject.Parse(json);
                string tagName = root["tag_name"] != null ? root["tag_name"].ToString() : string.Empty;
                string title = root["name"] != null ? root["name"].ToString() : tagName;
                string body = root["body"] != null ? root["body"].ToString() : string.Empty;

                Version parsedVersion = NormalizeAndParseVersion(tagName);
                if (parsedVersion == null)
                {
                    parsedVersion = NormalizeAndParseVersion(title);
                }
                if (parsedVersion == null)
                {
                    return null;
                }

                string downloadUrl = string.Empty;
                long assetSize = 0;

                JArray assets = root["assets"] as JArray;
                if (assets != null)
                {
                    // 1. Приоритет: zip с модом
                    foreach (JToken asset in assets)
                    {
                        string name = asset["name"] != null ? asset["name"].ToString() : string.Empty;
                        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            downloadUrl = asset["browser_download_url"] != null ? asset["browser_download_url"].ToString() : string.Empty;
                            long parsedSize;
                            if (asset["size"] != null && long.TryParse(asset["size"].ToString(), out parsedSize))
                            {
                                assetSize = parsedSize;
                            }
                            break;
                        }
                    }
                }

                // 2. Резерв: zipball исходников репозитория
                if (string.IsNullOrEmpty(downloadUrl))
                {
                    downloadUrl = root["zipball_url"] != null ? root["zipball_url"].ToString() : string.Empty;
                }

                return new ReleaseInfo
                {
                    TagName = tagName,
                    Version = parsedVersion,
                    Title = title,
                    Changelog = CleanMarkdownChangelog(body),
                    DownloadUrl = downloadUrl,
                    AssetSizeBytes = assetSize
                };
            }
            catch (Exception ex)
            {
                TranslationEngine.LogError("[UpdateService] Ошибка парсинга JSON релиза: " + ex.Message);
                return null;
            }
        }

        public static Version NormalizeAndParseVersion(string input)
        {
            if (string.IsNullOrEmpty(input)) return null;

            Match match = Regex.Match(input, @"(\d+)\.(\d+)(?:\.(\d+))?(?:\.(\d+))?");
            if (!match.Success) return null;

            int major = int.Parse(match.Groups[1].Value);
            int minor = int.Parse(match.Groups[2].Value);
            int build = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
            int revision = match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : 0;

            return new Version(major, minor, build, revision);
        }

        public static Version GetCurrentInstalledVersion()
        {
            try
            {
                string modPath = TranslationEngine.CachedModPath;
                if (string.IsNullOrEmpty(modPath) || !Directory.Exists(modPath))
                {
                    string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                    string localLow = Path.Combine(Path.GetDirectoryName(appData), "LocalLow");
                    modPath = Path.Combine(localLow, "Freehold Games", "CavesOfQud", "Mods", "RussianLocalization");
                }

                if (!string.IsNullOrEmpty(modPath) && Directory.Exists(modPath))
                {
                    string manifestPath = Path.Combine(modPath, "manifest.json");
                    if (File.Exists(manifestPath))
                    {
                        string content = File.ReadAllText(manifestPath, System.Text.Encoding.UTF8);
                        JObject j = JObject.Parse(content);
                        string vStr = j["Version"] != null ? j["Version"].ToString() : null;
                        Version v = NormalizeAndParseVersion(vStr);
                        if (v != null) return v;
                    }
                }
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning("[UpdateService] Не удалось прочитать версию из manifest.json: " + ex.Message);
            }

            return new Version(1, 0, 27, 0);
        }

        private static string CleanMarkdownChangelog(string raw)
        {
            if (string.IsNullOrEmpty(raw) || string.IsNullOrEmpty(raw.Trim())) return "Список изменений отсутствует.";

            string text = raw.Replace("\r\n", "\n");
            // Убираем маркдаун-заголовки ###
            text = Regex.Replace(text, @"^#{1,6}\s*", "", RegexOptions.Multiline);
            // Заменяем маркдаун списки * и - на красивые маркеры
            text = Regex.Replace(text, @"^\s*[\*\-]\s+", "  • ", RegexOptions.Multiline);
            // Убираем жирный шрифт **текст**
            text = Regex.Replace(text, @"\*\*(.*?)\*\*", "$1");
            // Ограничиваем длину при очень больших описаниях
            if (text.Length > 1200)
            {
                text = text.Substring(0, 1190) + "\n... [полный список на GitHub]";
            }

            return text.Trim();
        }

        private static void TryShowAutoUpdatePrompt()
        {
            if (SkipPrivateQaUpdate()) return;
            if (AvailableRelease == null) return;

            string snoozeKey = PrefKeySnoozedPrefix + AvailableRelease.TagName;
            try
            {
                if (PlayerPrefs.GetInt(snoozeKey, 0) == 1)
                {
                    return; // Пользователь уже нажал «Напомнить позже» для этой версии
                }
            }
            catch { }

            PromptShownThisSession = true;

            string dialogText =
                "{{G|Доступно обновление русского перевода Caves of Qud!}}\n\n" +
                "{{W|Новая версия:}} {{Y|" + AvailableRelease.TagName + "}} " +
                "{{K|(текущая: " + GetCurrentInstalledVersion() + ")}}\n\n" +
                "{{C|Что нового:}}\n" +
                AvailableRelease.Changelog + "\n\n" +
                "{{W|Скачать и установить обновление прямо сейчас?}}\n" +
                "{{K|(После установки перезапустите игру вручную, чтобы применить изменения)}}";

            try
            {
                DialogResult result = Popup.ShowYesNo(dialogText, defaultResult: DialogResult.No);
                if (result == DialogResult.Yes)
                {
                    StartDownloadAndInstall(AvailableRelease);
                }
                else
                {
                    // Откладываем уведомление для этого релиза
                    try
                    {
                        PlayerPrefs.SetInt(snoozeKey, 1);
                        PlayerPrefs.Save();
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                TranslationEngine.LogError("[UpdateService] Ошибка отображения Popup.ShowYesNo: " + ex.Message);
            }
        }

        public static void StartDownloadAndInstall(ReleaseInfo release)
        {
            if (SkipPrivateQaUpdate()) return;
            if (release == null || string.IsNullOrEmpty(release.DownloadUrl))
            {
                ShowInGameNotification("Ошибка: ссылка на скачивание релиза недоступна.");
                return;
            }

            IsDownloading = true;
            Task.Run(() =>
            {
                DownloadAndApply(release);
            });
        }

        private static void DownloadAndApply(ReleaseInfo release)
        {
            if (SkipPrivateQaUpdate()) return;
            string tempDir = Path.Combine(Path.GetTempPath(), "CoQ_RussianLocalization_Update");
            string zipPath = Path.Combine(tempDir, "update.zip");
            string extractDir = Path.Combine(tempDir, "extracted");

            try
            {
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, true); } catch { }
                }
                Directory.CreateDirectory(tempDir);
                Directory.CreateDirectory(extractDir);

                TranslationEngine.LogInfo("[UpdateService] Скачивание архива обновления: " + release.DownloadUrl);

                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                }
                catch { }

                using (var client = new TimeoutWebClient(180000))
                {
                    client.Headers[HttpRequestHeader.UserAgent] = UserAgent;
                    client.DownloadFile(release.DownloadUrl, zipPath);
                }

                TranslationEngine.LogInfo("[UpdateService] Архив скачан успешно. Размер: " + new FileInfo(zipPath).Length + " байт.");

                // Распаковываем ZIP штатными DeflateStream/System.dll: типов ZipArchive/ZipFile
                // нет в наборе сборок, которые компилятор модов Qud передаёт Roslyn.
                ExtractZipArchive(zipPath, extractDir);

                // Ищем папку мода по manifest.json ожидаемой версии.
                string sourceDir = null;
                foreach (string manifestFile in Directory.GetFiles(extractDir, "manifest.json", SearchOption.AllDirectories))
                {
                    try
                    {
                        JObject manifest = JObject.Parse(File.ReadAllText(manifestFile));
                        string versionText = manifest["Version"] != null ? manifest["Version"].ToString() : null;
                        Version archiveVersion = NormalizeAndParseVersion(versionText);
                        if (archiveVersion == null || release.Version == null || archiveVersion != release.Version) continue;
                        string candidateDir = Path.GetDirectoryName(manifestFile);
                        if (candidateDir != null && File.Exists(Path.Combine(candidateDir, "RussianLocalization.cs")))
                        {
                            sourceDir = candidateDir;
                            break;
                        }
                    }
                    catch { }
                }
                if (string.IsNullOrEmpty(sourceDir))
                    throw new InvalidDataException("В архиве обновления не найден корректный manifest.json версии " + release.Version);

                string modPath = TranslationEngine.CachedModPath;
                if (string.IsNullOrEmpty(modPath) || !Directory.Exists(modPath))
                {
                    string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                    string localLow = Path.Combine(Path.GetDirectoryName(appData), "LocalLow");
                    modPath = Path.Combine(localLow, "Freehold Games", "CavesOfQud", "Mods", "RussianLocalization");
                }
                if (string.IsNullOrEmpty(modPath) || !Directory.Exists(modPath))
                    throw new DirectoryNotFoundException("Не найдена папка установленного мода: " + modPath);

                // Резервная копия перед заменой файлов.
                string backupDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "CavesOfQud_Mod_Backups");
                Directory.CreateDirectory(backupDir);
                string backupPath = Path.Combine(backupDir, "RussianLocalization.backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                CopyDirectory(modPath, backupPath);

                // Состав нового пакета.
                var newFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
                    newFiles.Add(GetRelativePath(sourceDir, file));

                foreach (string file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
                {
                    string rel = GetRelativePath(sourceDir, file);
                    string dst = Path.Combine(modPath, rel);
                    string dstDir = Path.GetDirectoryName(dst);
                    if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);
                    File.Copy(file, dst, true);
                }

                // Убираем устаревшие файлы мода, сохраняя пользовательские маркеры,
                // логи и служебные каталоги вроде .git.
                string sep = Path.DirectorySeparatorChar.ToString();
                foreach (string file in Directory.GetFiles(modPath, "*", SearchOption.AllDirectories))
                {
                    string rel = GetRelativePath(modPath, file);
                    if (newFiles.Contains(rel)) continue;
                    if (rel.StartsWith(".git" + sep, StringComparison.OrdinalIgnoreCase) || rel.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                    string name = Path.GetFileName(file);
                    if (name.Equals("enable_text_logging.txt", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("disable_text_logging.txt", StringComparison.OrdinalIgnoreCase)
                        || name.Equals(".sol-qa-updater-hold.txt", StringComparison.OrdinalIgnoreCase)) continue;
                    string ext = Path.GetExtension(file);
                    bool inSplitParts = rel.StartsWith("dictionary_parts" + sep, StringComparison.OrdinalIgnoreCase)
                        || rel.StartsWith("forms_dictionary_parts" + sep, StringComparison.OrdinalIgnoreCase);
                    bool modContentExt = ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".json", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".png", StringComparison.OrdinalIgnoreCase);
                    if (!inSplitParts && !modContentExt) continue;
                    try { File.Delete(file); } catch { }
                }

                try { Directory.Delete(tempDir, true); } catch { }
                TranslationEngine.LogInfo("[UpdateService] Обновление " + release.TagName + " установлено. Требуется перезапуск игры вручную.");
                ShowInGameNotification("Обновление " + release.TagName + " установлено. Перезапустите игру вручную, чтобы применить изменения.");
            }
            catch (Exception ex)
            {
                TranslationEngine.LogError("[UpdateService] Сбой при обновлении: " + ex);
                ShowInGameNotification("Не удалось применить обновление: " + ex.Message);
            }
            finally
            {
                IsDownloading = false;
            }
        }

        private static readonly uint[] Crc32Table = BuildCrc32Table();

        private static uint[] BuildCrc32Table()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                table[i] = c;
            }
            return table;
        }

        private static uint UpdateCrc32(uint crc, byte[] data, int offset, int count)
        {
            uint[] table = Crc32Table;
            int end = offset + count;
            for (int i = offset; i < end; i++)
                crc = table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        private static int ReadZipUInt16(byte[] data, int offset)
        {
            if (offset < 0 || offset + 2 > data.Length) throw new InvalidDataException("Архив обновления повреждён");
            return data[offset] | (data[offset + 1] << 8);
        }

        private static long ReadZipUInt32(byte[] data, int offset)
        {
            if (offset < 0 || offset + 4 > data.Length) throw new InvalidDataException("Архив обновления повреждён");
            return (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
        }

        // Минимальный ZIP-экстрактор (stored/deflate) без System.IO.Compression.ZipArchive:
        // в рантайме Qud компилятор модов ссылается не на все сборки из CoQ_Data/Managed.
        private static void ExtractZipArchive(string zipPath, string extractDir)
        {
            byte[] data = File.ReadAllBytes(zipPath);
            if (data.Length < 22) throw new InvalidDataException("Архив обновления пуст или повреждён");
            int eocd = -1;
            int minPos = Math.Max(0, data.Length - 22 - 65535);
            for (int i = data.Length - 22; i >= minPos; i--)
            {
                if (data[i] == 0x50 && data[i + 1] == 0x4B && data[i + 2] == 0x05 && data[i + 3] == 0x06)
                {
                    eocd = i;
                    break;
                }
            }
            if (eocd < 0) throw new InvalidDataException("В архиве обновления не найден конец ZIP-каталога");
            int entryCount = ReadZipUInt16(data, eocd + 10);
            long centralSize = ReadZipUInt32(data, eocd + 12);
            long centralOffset = ReadZipUInt32(data, eocd + 16);
            if (entryCount == 0xFFFF || centralOffset == 0xFFFFFFFFL || centralSize == 0xFFFFFFFFL)
                throw new InvalidDataException("ZIP64 не поддерживается");
            if (entryCount <= 0 || entryCount > 4096 || centralOffset < 0 || centralSize < 0
                || centralOffset + centralSize > data.Length)
                throw new InvalidDataException("Некорректный ZIP-каталог обновления");

            string root = Path.GetFullPath(extractDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            int pos = (int)centralOffset;
            byte[] buffer = new byte[81920];
            for (int index = 0; index < entryCount; index++)
            {
                if (pos + 46 > data.Length || ReadZipUInt32(data, pos) != 0x02014B50L)
                    throw new InvalidDataException("Повреждён центральный каталог ZIP");
                int flags = ReadZipUInt16(data, pos + 8);
                int method = ReadZipUInt16(data, pos + 10);
                uint expectedCrc = (uint)ReadZipUInt32(data, pos + 16);
                long compressedSize = ReadZipUInt32(data, pos + 20);
                long uncompressedSize = ReadZipUInt32(data, pos + 24);
                int nameLen = ReadZipUInt16(data, pos + 28);
                int extraLen = ReadZipUInt16(data, pos + 30);
                int commentLen = ReadZipUInt16(data, pos + 32);
                long localOffset = ReadZipUInt32(data, pos + 42);
                if ((flags & 1) != 0) throw new InvalidDataException("Зашифрованные файлы в архиве не поддерживаются");
                if (nameLen <= 0 || pos + 46 + nameLen + extraLen + commentLen > data.Length)
                    throw new InvalidDataException("Повреждена запись ZIP-каталога");
                if (compressedSize == 0xFFFFFFFFL || uncompressedSize == 0xFFFFFFFFL || localOffset == 0xFFFFFFFFL)
                    throw new InvalidDataException("ZIP64 не поддерживается");
                string name = Encoding.UTF8.GetString(data, pos + 46, nameLen);
                pos += 46 + nameLen + extraLen + commentLen;

                string normalized = name.Replace('\\', '/');
                if (normalized.StartsWith("/", StringComparison.Ordinal) || normalized.IndexOf(':') >= 0)
                    throw new InvalidDataException("Недопустимый путь в архиве обновления: " + name);
                string[] segments = normalized.Split('/');
                for (int s = 0; s < segments.Length; s++)
                    if (segments[s] == "..") throw new InvalidDataException("Недопустимый путь в архиве обновления: " + name);
                string target = Path.GetFullPath(Path.Combine(extractDir, normalized.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Недопустимый путь в архиве обновления: " + name);
                if (normalized.EndsWith("/", StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                if (method != 0 && method != 8) throw new InvalidDataException("Неподдерживаемый метод сжатия в архиве: " + method);
                if (compressedSize < 0 || compressedSize > int.MaxValue || uncompressedSize < 0 || uncompressedSize > 512L * 1024 * 1024)
                    throw new InvalidDataException("Некорректный размер файла в архиве: " + name);
                if (localOffset < 0 || localOffset + 30 > data.Length || ReadZipUInt32(data, (int)localOffset) != 0x04034B50L)
                    throw new InvalidDataException("Повреждён локальный заголовок ZIP: " + name);
                int localNameLen = ReadZipUInt16(data, (int)localOffset + 26);
                int localExtraLen = ReadZipUInt16(data, (int)localOffset + 28);
                long dataStart = localOffset + 30 + localNameLen + localExtraLen;
                if (dataStart < 0 || dataStart + compressedSize > data.Length)
                    throw new InvalidDataException("Выход за границы архива: " + name);
                string targetDir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);
                uint crc = 0xFFFFFFFFu;
                long written = 0;
                using (var input = new MemoryStream(data, (int)dataStart, (int)compressedSize, false))
                using (Stream source = method == 8 ? (Stream)new DeflateStream(input, CompressionMode.Decompress) : input)
                using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        written += read;
                        if (written > 512L * 1024 * 1024) throw new InvalidDataException("Слишком большой файл в архиве: " + name);
                        crc = UpdateCrc32(crc, buffer, 0, read);
                        output.Write(buffer, 0, read);
                    }
                }
                if (written != uncompressedSize)
                    throw new InvalidDataException("Размер распакованного файла не совпадает: " + name);
                if ((crc ^ 0xFFFFFFFFu) != expectedCrc)
                    throw new InvalidDataException("Не совпала контрольная сумма файла: " + name);
            }
        }

        private static string GetRelativePath(string root, string path)
        {
            string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string fullPath = Path.GetFullPath(path);
            return fullPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                ? fullPath.Substring(normalizedRoot.Length)
                : Path.GetFileName(fullPath);
        }

        private static void CopyDirectory(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            foreach (string file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                string rel = GetRelativePath(sourceDir, file);
                string dst = Path.Combine(targetDir, rel);
                string dstDir = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);
                File.Copy(file, dst, true);
            }
        }

        private static void TryShowPendingNotification()
        {
            string message = _pendingNotification;
            if (string.IsNullOrEmpty(message)) return;
            _pendingNotification = null;
            try
            {
                Popup.Show(message);
            }
            catch (Exception ex)
            {
                try { TranslationEngine.LogInfo("[UpdateService] " + message + " (" + ex.Message + ")"); } catch { }
            }
        }

        private static void ShowInGameNotification(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            _pendingNotification = message;
            try { TranslationEngine.LogInfo("[UpdateService] " + message); } catch { }
        }
    }
}
