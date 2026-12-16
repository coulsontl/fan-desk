using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace FanDesk
{
    internal static class Program
    {
        private const string AppName = "FanDesk";
        private const string AppVersion = "1.0.0";
        private const string MutexName = @"Global\FanDesk_SingleInstance_v1";
        private const int FirstPort = 48271;
        private const int PortSearchCount = 20;
        private const int RefreshIntervalMs = 1500;

        private static readonly object stateLock = new object();
        private static readonly ManualResetEvent stopEvent = new ManualResetEvent(false);
        private static Dictionary<string, FanProfile> knownProfiles = new Dictionary<string, FanProfile>(StringComparer.OrdinalIgnoreCase);

        private static string appDir = "";
        private static string configPath = "";
        private static string portPath = "";
        private static string userRuntimeDir = "";
        private static string userPortPath = "";
        private static string userInstallPathFile = "";
        private static string userAutoStartStateFile = "";
        private static string executablePath = "";
        private static int port;
        private static string apiToken = "";
        private static HttpListener httpListener;
        private static Computer computer;
        private static UpdateVisitor updateVisitor;
        private static Mutex instanceMutex;
        private static NotifyIcon trayIcon;
        private static ContextMenuStrip trayMenu;
        private static Icon trayIconImage;
        private static ToolStripMenuItem menuDefault;
        private static ToolStripMenuItem menuSilent;
        private static ToolStripMenuItem menuBalanced;
        private static ToolStripMenuItem menuCooling;
        private static ToolStripMenuItem menuCustom;
        private static IntPtr windowBigIconHandle = IntPtr.Zero;
        private static IntPtr windowSmallIconHandle = IntPtr.Zero;
        private static readonly object windowIconLock = new object();

        private static volatile Snapshot latestSnapshot;
        private static volatile string activeMode = "default";
        private static volatile string theme = "light";
        private static volatile bool failSafeTriggered;
        private static volatile string failSafeReason = "";
        private static volatile bool customPresetSaved;
        private static volatile bool exiting;

        private static bool isAdmin;
        private static bool pawnIoInstalled;
        private static int consecutiveTempBreach;
        private static int consecutiveGpuNullReads;
        private static long lastGpuRecoveryTicks;
        private static Dictionary<string, int> customPreset = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static string localHostName = "本机";
        private static Dictionary<string, FanProfileConfig> fanProfiles = new Dictionary<string, FanProfileConfig>(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, PresetConfig> presetConfigs = new Dictionary<string, PresetConfig>(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, object> configExtras = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private const string BootSessionSubKey = @"SOFTWARE\FanDeskBootSession";
        private static bool sameBootSession;
        private static string savedLastMode = "default";
        private static Dictionary<string, int> manualTargets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static long lastPanelOpenTicks;
        private static int exitStarted;
        private static int cleanupStarted;

        private static List<IHardware> allHardware = new List<IHardware>();
        private static Dictionary<string, ISensor> sensorById = new Dictionary<string, ISensor>(StringComparer.OrdinalIgnoreCase);
        private static List<ISensor> motherboardSensors = new List<ISensor>();
        private static List<IHardware> storageHardware = new List<IHardware>();
        private static List<FanBinding> fanBindings = new List<FanBinding>();
        private static Dictionary<string, FanBinding> fanBindingsById = new Dictionary<string, FanBinding>(StringComparer.OrdinalIgnoreCase);
        private static IHardware cpuHardware;
        private static IHardware gpuHardware;
        private static IHardware motherboardHardware;
        private static IHardware memoryHardware;

        private const int RemoteCacheTtlMs = 4500;
        private const int RemoteSshTimeoutMs = 8000;
        private static List<RemoteHostConfig> remoteHosts = new List<RemoteHostConfig>();
        private static readonly object remoteCacheTableLock = new object();
        private static readonly Dictionary<string, RemoteCacheEntry> remoteCacheEntries = new Dictionary<string, RemoteCacheEntry>(StringComparer.OrdinalIgnoreCase);

        private const string AutoStartTaskName = "FanDeskAutoStart";
        private static readonly object autoStartLock = new object();
        // 只整体替换为新的不可变实例，读取侧无需加锁。
        private static volatile AutoStartInfo cachedAutoStart = new AutoStartInfo();

        [STAThread]
        private static void Main(string[] args)
        {
            bool silent = false;
            bool noTray = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--silent", StringComparison.OrdinalIgnoreCase))
                {
                    silent = true;
                }
                else if (string.Equals(args[i], "--no-tray", StringComparison.OrdinalIgnoreCase))
                {
                    noTray = true;
                }
            }

            appDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            configPath = Path.Combine(appDir, "config.json");
            portPath = Path.Combine(appDir, "runtime.port");
            userRuntimeDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".fandesk");
            userPortPath = Path.Combine(userRuntimeDir, "runtime.port");
            userInstallPathFile = Path.Combine(userRuntimeDir, "install.path");
            userAutoStartStateFile = Path.Combine(userRuntimeDir, "autostart.state");
            executablePath = ResolveExecutablePath();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool createdNew = false;
            try
            {
                instanceMutex = new Mutex(true, MutexName, out createdNew);
            }
            catch (UnauthorizedAccessException)
            {
                createdNew = false;
            }

            if (!createdNew)
            {
                WakeExistingInstance();
                return;
            }

            try
            {
                isAdmin = DetectAdmin();
                pawnIoInstalled = DetectPawnIo();
                LoadConfig();
                sameBootSession = CheckAndMarkBootSession();
                InitializeHardware();
                apiToken = GenerateApiToken();
                RefreshAutoStartCache();
                StartHttpServer();
                WritePortFile();
                if (!noTray)
                {
                    InitializeTray();
                }

                Application.ApplicationExit += delegate { Cleanup(); };
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                SystemEvents.SessionEnding += OnSessionEnding;
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                {
                    Debug.WriteLine(e.Exception.ToString());
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
                {
                    Debug.WriteLine(Convert.ToString(e.ExceptionObject, CultureInfo.InvariantCulture));
                    Cleanup();
                };

                if (!silent)
                {
                    OpenPanel();
                }

                Application.Run(new ApplicationContext());
            }
            catch (Exception ex)
            {
                MessageBox.Show("FanDesk 启动失败：\n" + ex.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                Cleanup();
            }
            finally
            {
                Cleanup();
                try
                {
                    if (instanceMutex != null)
                    {
                        instanceMutex.ReleaseMutex();
                        instanceMutex.Dispose();
                        instanceMutex = null;
                    }
                }
                catch (Exception)
                {
                }
            }
        }

        private static string GenerateApiToken()
        {
            byte[] bytes = new byte[16];
            using (RNGCryptoServiceProvider randomProvider = new RNGCryptoServiceProvider())
            {
                randomProvider.GetBytes(bytes);
            }

            StringBuilder builder = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
            {
                builder.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            }
            return builder.ToString();
        }

        private static void WakeExistingInstance()
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    string content = ReadPortFileContent(portPath);
                    if (content.Length == 0)
                    {
                        content = ReadPortFileContent(userPortPath);
                    }
                    if (content.Length > 0)
                    {
                        int separatorIndex = content.IndexOf(':');
                        if (separatorIndex > 0)
                        {
                            string portText = content.Substring(0, separatorIndex);
                            string tokenText = content.Substring(separatorIndex + 1);
                            int existingPort;
                            if (tokenText.Length > 0 &&
                                int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out existingPort) &&
                                existingPort > 0 && existingPort < 65536)
                            {
                                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(
                                    "http://127.0.0.1:" + existingPort.ToString(CultureInfo.InvariantCulture) + "/api/show");
                                request.Method = "POST";
                                request.ContentLength = 0;
                                request.Timeout = 1500;
                                request.ReadWriteTimeout = 1500;
                                request.Proxy = null;
                                request.Headers["X-FanDesk-Token"] = tokenText;
                                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                                {
                                    using (Stream responseStream = response.GetResponseStream())
                                    {
                                        if (responseStream != null)
                                        {
                                            using (StreamReader reader = new StreamReader(responseStream, Encoding.UTF8))
                                            {
                                                string responseBody = reader.ReadToEnd();
                                                JavaScriptSerializer serializer = new JavaScriptSerializer();
                                                Dictionary<string, object> payload =
                                                    serializer.Deserialize<Dictionary<string, object>>(responseBody);
                                                object okValue;
                                                if (payload != null && payload.TryGetValue("ok", out okValue) &&
                                                    okValue is bool && (bool)okValue)
                                                {
                                                    return;
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception)
                {
                }

                Thread.Sleep(250);
            }
        }

        private static bool DetectAdmin()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool DetectPawnIo()
        {
            try
            {
                return LibreHardwareMonitor.PawnIo.PawnIo.IsInstalled;
            }
            catch (Exception)
            {
            }

            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO"))
                {
                    if (key != null && key.GetValue("DisplayVersion") != null)
                    {
                        return true;
                    }
                }
            }
            catch (Exception)
            {
            }

            return false;
        }

        private static void LoadConfig()
        {
            theme = "light";
            activeMode = "default";
            savedLastMode = "default";
            manualTargets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            customPreset = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            customPresetSaved = false;
            localHostName = "本机";
            fanProfiles = new Dictionary<string, FanProfileConfig>(StringComparer.OrdinalIgnoreCase);
            presetConfigs = new Dictionary<string, PresetConfig>(StringComparer.OrdinalIgnoreCase);
            configExtras = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            knownProfiles = new Dictionary<string, FanProfile>(StringComparer.OrdinalIgnoreCase);
            remoteHosts = new List<RemoteHostConfig>();

            if (!File.Exists(configPath))
            {
                BuildProfilesFromConfig();
                return;
            }

            try
            {
                string json = File.ReadAllText(configPath, Encoding.UTF8);
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                Dictionary<string, object> data = serializer.Deserialize<Dictionary<string, object>>(json);
                if (data == null)
                {
                    return;
                }

                object themeValue;
                if (data.TryGetValue("theme", out themeValue) && themeValue != null)
                {
                    string loadedTheme = Convert.ToString(themeValue, CultureInfo.InvariantCulture);
                    if (string.Equals(loadedTheme, "dark", StringComparison.OrdinalIgnoreCase))
                    {
                        theme = "dark";
                    }
                    else if (string.Equals(loadedTheme, "light", StringComparison.OrdinalIgnoreCase))
                    {
                        theme = "light";
                    }
                }

                object customValue;
                if (data.TryGetValue("custom", out customValue) && customValue != null)
                {
                    Dictionary<string, object> customData = customValue as Dictionary<string, object>;
                    if (customData != null)
                    {
                        foreach (KeyValuePair<string, object> pair in customData)
                        {
                            try
                            {
                                int value = Convert.ToInt32(pair.Value, CultureInfo.InvariantCulture);
                                if (value < 0)
                                {
                                    value = 0;
                                }
                                if (value > 100)
                                {
                                    value = 100;
                                }
                                customPreset[pair.Key] = value;
                            }
                            catch (Exception)
                            {
                            }
                        }
                    }
                }

                object lastModeValue;
                if (data.TryGetValue("lastMode", out lastModeValue) && lastModeValue != null)
                {
                    string loadedLastMode = Convert.ToString(lastModeValue, CultureInfo.InvariantCulture);
                    if (!string.IsNullOrEmpty(loadedLastMode))
                    {
                        loadedLastMode = loadedLastMode.Trim().ToLowerInvariant();
                        if (string.Equals(loadedLastMode, "default", StringComparison.Ordinal) ||
                            string.Equals(loadedLastMode, "silent", StringComparison.Ordinal) ||
                            string.Equals(loadedLastMode, "balanced", StringComparison.Ordinal) ||
                            string.Equals(loadedLastMode, "cooling", StringComparison.Ordinal) ||
                            string.Equals(loadedLastMode, "custom", StringComparison.Ordinal) ||
                            string.Equals(loadedLastMode, "manual", StringComparison.Ordinal))
                        {
                            savedLastMode = loadedLastMode;
                        }
                    }
                }

                object manualTargetsValue;
                if (data.TryGetValue("manualTargets", out manualTargetsValue) && manualTargetsValue != null)
                {
                    Dictionary<string, object> manualData = manualTargetsValue as Dictionary<string, object>;
                    if (manualData != null)
                    {
                        foreach (KeyValuePair<string, object> pair in manualData)
                        {
                            string targetKey = pair.Key == null ? "" : pair.Key.Trim();
                            if (targetKey.Length == 0 || pair.Value == null)
                            {
                                continue;
                            }
                            try
                            {
                                int value = Convert.ToInt32(pair.Value, CultureInfo.InvariantCulture);
                                manualTargets[targetKey] = ClampPercent(value, 0, 100);
                            }
                            catch (Exception)
                            {
                            }
                        }
                    }
                }

                object localHostValue;
                if (data.TryGetValue("localHostName", out localHostValue))
                {
                    configExtras["localHostName"] = localHostValue;
                }
                string loadedHostName = TrimToLength(GetConfigString(data, "localHostName"), 48);
                if (loadedHostName.Length > 0)
                {
                    localHostName = loadedHostName;
                }

                object profilesValue;
                if (data.TryGetValue("fanProfiles", out profilesValue))
                {
                    configExtras["fanProfiles"] = profilesValue;
                }
                Dictionary<string, object> profilesData = profilesValue as Dictionary<string, object>;
                if (profilesData != null)
                {
                    foreach (KeyValuePair<string, object> pair in profilesData)
                    {
                        string controlId = pair.Key == null ? "" : pair.Key.Trim();
                        Dictionary<string, object> profileData = pair.Value as Dictionary<string, object>;
                        if (controlId.Length == 0 || profileData == null)
                        {
                            continue;
                        }

                        FanProfileConfig config = new FanProfileConfig();
                        config.label = TrimToLength(GetConfigString(profileData, "label"), 48);
                        if (config.label.Length == 0)
                        {
                            config.label = "风扇";
                        }

                        string role = GetConfigString(profileData, "role");
                        if (string.IsNullOrEmpty(role))
                        {
                            role = "case";
                        }
                        role = role.ToLowerInvariant();
                        if (!string.Equals(role, "cpu", StringComparison.Ordinal) &&
                            !string.Equals(role, "pump", StringComparison.Ordinal) &&
                            !string.Equals(role, "gpu", StringComparison.Ordinal) &&
                            !string.Equals(role, "case", StringComparison.Ordinal))
                        {
                            role = "case";
                        }
                        config.role = role;
                        config.canStop = GetConfigBool(profileData, "canStop", false);

                        int minPercent;
                        if (TryGetConfigInt(profileData, "minPercent", out minPercent))
                        {
                            config.minPercent = ClampPercent(minPercent, 0, 100);
                        }
                        int maxPercent;
                        if (TryGetConfigInt(profileData, "maxPercent", out maxPercent))
                        {
                            config.maxPercent = ClampPercent(maxPercent, 0, 100);
                        }
                        if (config.maxPercent < config.minPercent)
                        {
                            config.maxPercent = config.minPercent;
                        }

                        int noiseThreshold;
                        if (TryGetConfigInt(profileData, "noiseThreshold", out noiseThreshold) &&
                            noiseThreshold >= 0 && noiseThreshold <= 100)
                        {
                            config.noiseThreshold = noiseThreshold;
                        }

                        config.hint = TrimToLength(GetConfigString(profileData, "hint"), 96);

                        int order;
                        if (TryGetConfigInt(profileData, "order", out order))
                        {
                            config.order = order;
                        }

                        config.known = GetConfigBool(profileData, "known", false);
                        fanProfiles[controlId] = config;
                    }
                }

                object presetsValue;
                if (data.TryGetValue("presets", out presetsValue))
                {
                    configExtras["presets"] = presetsValue;
                }
                Dictionary<string, object> presetsData = presetsValue as Dictionary<string, object>;
                if (presetsData != null)
                {
                    string[] presetModes = new string[] { "silent", "balanced", "cooling" };
                    for (int modeIndex = 0; modeIndex < presetModes.Length; modeIndex++)
                    {
                        string mode = presetModes[modeIndex];
                        object itemValue;
                        if (!presetsData.TryGetValue(mode, out itemValue))
                        {
                            continue;
                        }
                        Dictionary<string, object> itemData = itemValue as Dictionary<string, object>;
                        if (itemData == null)
                        {
                            continue;
                        }

                        PresetConfig preset = new PresetConfig();
                        preset.label = TrimToLength(GetConfigString(itemData, "label"), 48);
                        preset.desc = TrimToLength(GetConfigString(itemData, "desc"), 96);

                        object targetsValue;
                        if (itemData.TryGetValue("targets", out targetsValue) && targetsValue != null)
                        {
                            Dictionary<string, object> targetsData = targetsValue as Dictionary<string, object>;
                            if (targetsData != null)
                            {
                                foreach (KeyValuePair<string, object> targetPair in targetsData)
                                {
                                    string targetId = targetPair.Key == null ? "" : targetPair.Key.Trim();
                                    if (targetId.Length == 0 || targetPair.Value == null)
                                    {
                                        continue;
                                    }
                                    try
                                    {
                                        int percent = Convert.ToInt32(targetPair.Value, CultureInfo.InvariantCulture);
                                        preset.targets[targetId] = ClampPercent(percent, 0, 100);
                                    }
                                    catch (Exception)
                                    {
                                    }
                                }
                            }
                        }

                        presetConfigs[mode] = preset;
                    }
                }

                object hostsValue;
                if (data.TryGetValue("remoteHosts", out hostsValue) && hostsValue != null)
                {
                    List<RemoteHostConfig> loadedHosts = ParseRemoteHosts(hostsValue);
                    if (loadedHosts.Count > 0)
                    {
                        remoteHosts = loadedHosts;
                    }
                }

                customPresetSaved = customPreset.Count > 0;
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }
            finally
            {
                BuildProfilesFromConfig();
            }
        }

        private static void BuildProfilesFromConfig()
        {
            Dictionary<string, FanProfile> built = new Dictionary<string, FanProfile>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, FanProfileConfig> pair in fanProfiles)
            {
                FanProfileConfig config = pair.Value;
                string role = string.IsNullOrEmpty(config.role) ? "case" : config.role.ToLowerInvariant();
                bool canStop = config.canStop;
                int minPercent = config.minPercent;

                if (string.Equals(role, "cpu", StringComparison.Ordinal))
                {
                    canStop = false;
                    if (minPercent < 25)
                    {
                        minPercent = 25;
                    }
                }
                else if (string.Equals(role, "pump", StringComparison.Ordinal))
                {
                    canStop = false;
                    if (minPercent < 30)
                    {
                        minPercent = 30;
                    }
                }

                built[pair.Key] = new FanProfile(config.label, role, canStop, minPercent, config.maxPercent,
                    config.noiseThreshold, config.hint, config.known);
            }

            knownProfiles = built;
        }

        private static void SaveConfig()
        {
            string tempPath = configPath + ".tmp";
            try
            {
                Dictionary<string, object> data = new Dictionary<string, object>();
                data["theme"] = theme;
                data["lastMode"] = activeMode;
                data["custom"] = new Dictionary<string, int>(customPreset);
                data["manualTargets"] = new Dictionary<string, int>(manualTargets);
                data["remoteHosts"] = remoteHosts;
                data["localHostName"] = GetConfigExtra("localHostName", localHostName);
                data["fanProfiles"] = GetConfigExtra("fanProfiles", new Dictionary<string, object>());
                data["presets"] = GetConfigExtra("presets", new Dictionary<string, object>());
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                string json = serializer.Serialize(data);
                File.WriteAllText(tempPath, json, new UTF8Encoding(false));

                if (File.Exists(configPath))
                {
                    File.Replace(tempPath, configPath, null);
                }
                else
                {
                    File.Move(tempPath, configPath);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Copy(tempPath, configPath, true);
                        File.Delete(tempPath);
                    }
                }
                catch (Exception copyError)
                {
                    Debug.WriteLine(copyError.ToString());
                }
            }
        }

        private static object GetConfigExtra(string key, object defaultValue)
        {
            object value;
            if (configExtras.TryGetValue(key, out value))
            {
                return value;
            }
            return defaultValue;
        }

        private static List<RemoteHostConfig> ParseRemoteHosts(object hostsValue)
        {
            List<RemoteHostConfig> loadedHosts = new List<RemoteHostConfig>();
            IList items = hostsValue as IList;
            if (items == null)
            {
                return loadedHosts;
            }

            HashSet<string> seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object item in items)
            {
                Dictionary<string, object> hostData = item as Dictionary<string, object>;
                if (hostData == null)
                {
                    continue;
                }

                string id = GetConfigString(hostData, "id");
                string host = GetConfigString(hostData, "host");
                string user = GetConfigString(hostData, "user");
                if (!IsSafeRemoteToken(id) || !IsSafeRemoteToken(host) || !IsSafeRemoteToken(user))
                {
                    continue;
                }
                if (!seenIds.Add(id))
                {
                    continue;
                }

                RemoteHostConfig config = new RemoteHostConfig();
                config.id = id;
                config.host = host;
                config.user = user;

                string name = GetConfigString(hostData, "name");
                if (string.IsNullOrEmpty(name))
                {
                    name = id;
                }
                config.name = TrimToLength(name, 48);

                string desc = GetConfigString(hostData, "desc");
                config.desc = TrimToLength(desc, 64);
                loadedHosts.Add(config);
            }

            return loadedHosts;
        }

        private static string GetConfigString(Dictionary<string, object> data, string key)
        {
            object value;
            if (!data.TryGetValue(key, out value) || value == null)
            {
                return null;
            }
            return Convert.ToString(value, CultureInfo.InvariantCulture).Trim();
        }

        private static bool TryGetConfigInt(Dictionary<string, object> data, string key, out int value)
        {
            value = 0;
            object rawValue;
            if (!data.TryGetValue(key, out rawValue) || rawValue == null)
            {
                return false;
            }

            try
            {
                value = Convert.ToInt32(rawValue, CultureInfo.InvariantCulture);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool GetConfigBool(Dictionary<string, object> data, string key, bool defaultValue)
        {
            object rawValue;
            if (!data.TryGetValue(key, out rawValue) || rawValue == null)
            {
                return defaultValue;
            }
            if (rawValue is bool)
            {
                return (bool)rawValue;
            }

            try
            {
                return Convert.ToBoolean(rawValue, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return defaultValue;
            }
        }

        private static string TrimToLength(string value, int maxLength)
        {
            if (value == null)
            {
                return "";
            }

            string trimmed = value.Trim();
            if (trimmed.Length <= maxLength)
            {
                return trimmed;
            }
            return trimmed.Substring(0, maxLength);
        }

        private static bool IsSafeRemoteToken(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 64)
            {
                return false;
            }

            for (int i = 0; i < value.Length; i++)
            {
                char character = value[i];
                bool allowed = (character >= 'A' && character <= 'Z') ||
                               (character >= 'a' && character <= 'z') ||
                               (character >= '0' && character <= '9') ||
                               character == '.' || character == '_' || character == '-';
                if (!allowed)
                {
                    return false;
                }
            }

            return true;
        }

        private static RemoteHostConfig FindRemoteHostConfig(string id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return null;
            }

            foreach (RemoteHostConfig config in remoteHosts)
            {
                if (string.Equals(config.id, id, StringComparison.OrdinalIgnoreCase))
                {
                    return config;
                }
            }

            return null;
        }

        private static bool CheckAndMarkBootSession()
        {
            try
            {
                return CheckAndMarkBootSessionUnder(Registry.LocalMachine);
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (SecurityException)
            {
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
                return false;
            }

            try
            {
                return CheckAndMarkBootSessionUnder(Registry.CurrentUser);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
                return false;
            }
        }

        private static bool CheckAndMarkBootSessionUnder(RegistryKey root)
        {
            using (RegistryKey existingKey = root.OpenSubKey(BootSessionSubKey, false))
            {
                if (existingKey != null)
                {
                    return true;
                }
            }

            using (RegistryKey createdKey = root.CreateSubKey(
                BootSessionSubKey,
                RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryOptions.Volatile))
            {
                if (createdKey == null)
                {
                    return false;
                }
                createdKey.SetValue("Active", 1, RegistryValueKind.DWord);
            }

            return false;
        }

        private static void ClearBootSessionMarker()
        {
            ClearBootSessionMarkerUnder(Registry.LocalMachine);
            ClearBootSessionMarkerUnder(Registry.CurrentUser);
        }

        private static void ClearBootSessionMarkerUnder(RegistryKey root)
        {
            try
            {
                root.DeleteSubKey(BootSessionSubKey, false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }
        }

        private static void InitializeHardware()
        {
            computer = new Computer(new VolatileSettings());            computer.IsMotherboardEnabled = true;
            computer.IsCpuEnabled = true;
            computer.IsGpuEnabled = true;
            computer.IsStorageEnabled = true;
            computer.IsMemoryEnabled = true;
            computer.IsControllerEnabled = true;
            computer.Open();

            updateVisitor = new UpdateVisitor();

            lock (stateLock)
            {
                try
                {
                    computer.Accept(updateVisitor);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex.ToString());
                }

                CacheHardwareLocked();
                RestoreAllDefaultsLocked();
                if (sameBootSession)
                {
                    RestoreModeLocked(savedLastMode,
                        new Dictionary<string, int>(manualTargets, StringComparer.OrdinalIgnoreCase), false);
                }
                else
                {
                    activeMode = "default";
                    manualTargets.Clear();
                    SaveConfig();
                }
                RefreshLocked(false);
            }

            Thread monitorThread = new Thread(MonitorLoop);
            monitorThread.IsBackground = true;
            monitorThread.Name = "FanDeskSensorMonitor";
            monitorThread.Start();
        }

        private static void RebuildComputerLocked()
        {
            if (computer != null)
            {
                try
                {
                    computer.Close();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex.ToString());
                }
            }

            computer = new Computer(new VolatileSettings());
            computer.IsMotherboardEnabled = true;
            computer.IsCpuEnabled = true;
            computer.IsGpuEnabled = true;
            computer.IsStorageEnabled = true;
            computer.IsMemoryEnabled = true;
            computer.IsControllerEnabled = true;
            computer.Open();
            computer.Accept(updateVisitor);
            CacheHardwareLocked();
        }

        private static void MonitorLoop()
        {
            while (!exiting)
            {
                if (stopEvent.WaitOne(RefreshIntervalMs))
                {
                    break;
                }

                lock (stateLock)
                {
                    try
                    {
                        RefreshLocked(true);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine(ex.ToString());
                    }

                    try
                    {
                        if (gpuHardware != null)
                        {
                            double? gpuTemp = ReadGpuCoreTemp();
                            if (gpuTemp.HasValue)
                            {
                                consecutiveGpuNullReads = 0;
                            }
                            else
                            {
                                consecutiveGpuNullReads++;
                                long nowTicks = DateTime.UtcNow.Ticks;
                                bool cooldownElapsed = lastGpuRecoveryTicks == 0 ||
                                    nowTicks - lastGpuRecoveryTicks >= TimeSpan.TicksPerMinute * 5;
                                if (consecutiveGpuNullReads >= 10 && cooldownElapsed)
                                {
                                    lastGpuRecoveryTicks = nowTicks;
                                    consecutiveGpuNullReads = 0;
                                    RebuildComputerLocked();
                                    RefreshLocked(false);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine(ex.ToString());
                    }
                }
            }
        }

        private static void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode != PowerModes.Resume)
            {
                return;
            }

            Thread recoveryThread = new Thread(RecoverAfterResume);
            recoveryThread.IsBackground = true;
            recoveryThread.Name = "FanDeskResumeRecovery";
            recoveryThread.Start();
        }

        private static void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            if (e != null && e.Reason == SessionEndReasons.SystemShutdown)
            {
                ClearBootSessionMarker();
            }
            Cleanup();
        }

        private static void RecoverAfterResume()
        {
            Thread.Sleep(2000);
            if (exiting)
            {
                return;
            }

            string restoredMode = "default";
            try
            {
                lock (stateLock)
                {
                    bool hadFailSafe = failSafeTriggered;
                    string previousMode = activeMode;
                    Dictionary<string, int> previousManual = new Dictionary<string, int>(manualTargets, StringComparer.OrdinalIgnoreCase);

                    RebuildComputerLocked();
                    RestoreAllDefaultsLocked();
                    failSafeTriggered = false;
                    failSafeReason = "";
                    consecutiveTempBreach = 0;

                    if (!hadFailSafe && !string.Equals(previousMode, "default", StringComparison.OrdinalIgnoreCase))
                    {
                        RestoreModeLocked(previousMode, previousManual, false);
                        SaveConfig();
                    }
                    else
                    {
                        activeMode = "default";
                        manualTargets.Clear();
                        SaveConfig();
                    }

                    RefreshLocked(false);
                    restoredMode = activeMode;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }

            UpdateTrayChecksSafe();

            if (string.Equals(restoredMode, "default", StringComparison.OrdinalIgnoreCase))
            {
                ShowBalloon("FanDesk", "系统已从睡眠恢复，风扇保持 BIOS 默认。", ToolTipIcon.Info);
            }
            else
            {
                ShowBalloon("FanDesk", "系统已从睡眠恢复，已自动重新应用「" + GetModeLabel(restoredMode) + "」模式。", ToolTipIcon.Info);
            }
        }

        private static void CacheHardwareLocked()
        {
            allHardware = new List<IHardware>();
            sensorById = new Dictionary<string, ISensor>(StringComparer.OrdinalIgnoreCase);
            motherboardSensors = new List<ISensor>();
            storageHardware = new List<IHardware>();
            fanBindings = new List<FanBinding>();
            fanBindingsById = new Dictionary<string, FanBinding>(StringComparer.OrdinalIgnoreCase);
            cpuHardware = null;
            motherboardHardware = null;
            memoryHardware = null;

            IHardware nvidiaGpu = null;
            IHardware fallbackGpu = null;

            if (computer != null)
            {
                foreach (IHardware hardware in computer.Hardware)
                {
                    CollectHardware(hardware, ref nvidiaGpu, ref fallbackGpu);
                }
            }

            gpuHardware = nvidiaGpu != null ? nvidiaGpu : fallbackGpu;

            int originalOrder = 0;
            foreach (IHardware hardware in allHardware)
            {
                foreach (ISensor sensor in hardware.Sensors)
                {
                    if (sensor.SensorType != SensorType.Control || sensor.Control == null)
                    {
                        continue;
                    }

                    FanBinding binding = new FanBinding();
                    binding.ControlSensor = sensor;
                    binding.Control = sensor.Control;
                    binding.ControlId = sensor.Identifier.ToString();
                    binding.FanId = BuildFanIdentifier(binding.ControlId);
                    binding.Profile = GetProfile(binding.ControlId, sensor.Name, hardware.HardwareType);
                    binding.OriginalOrder = originalOrder;

                    ISensor fanSensor;
                    if (binding.FanId.Length > 0 && sensorById.TryGetValue(binding.FanId, out fanSensor))
                    {
                        binding.FanSensor = fanSensor;
                    }
                    else
                    {
                        binding.FanSensor = FindPairedFanSensor(hardware, sensor.Index);
                    }

                    originalOrder++;
                    fanBindings.Add(binding);
                    fanBindingsById[binding.ControlId] = binding;
                    fanBindingsById[binding.Control.Identifier.ToString()] = binding;
                }
            }

            fanBindings.Sort(delegate(FanBinding left, FanBinding right)
            {
                int leftOrder = GetKnownFanOrder(left.ControlId);
                int rightOrder = GetKnownFanOrder(right.ControlId);
                if (leftOrder < 0)
                {
                    leftOrder = 1000 + left.OriginalOrder;
                }
                if (rightOrder < 0)
                {
                    rightOrder = 1000 + right.OriginalOrder;
                }
                return leftOrder.CompareTo(rightOrder);
            });
        }

        private static void CollectHardware(IHardware hardware, ref IHardware nvidiaGpu, ref IHardware fallbackGpu)
        {
            allHardware.Add(hardware);

            foreach (ISensor sensor in hardware.Sensors)
            {
                string identifier = sensor.Identifier.ToString();
                if (!sensorById.ContainsKey(identifier))
                {
                    sensorById[identifier] = sensor;
                }
            }

            if (hardware.HardwareType == HardwareType.Cpu && cpuHardware == null)
            {
                cpuHardware = hardware;
            }
            else if (hardware.HardwareType == HardwareType.GpuNvidia && nvidiaGpu == null)
            {
                nvidiaGpu = hardware;
            }
            else if ((hardware.HardwareType == HardwareType.GpuAmd || hardware.HardwareType == HardwareType.GpuIntel) &&
                     fallbackGpu == null && !LooksLikeIntegratedGpu(hardware.Name))
            {
                fallbackGpu = hardware;
            }

            if (hardware.HardwareType == HardwareType.Motherboard && motherboardHardware == null)
            {
                motherboardHardware = hardware;
            }

            if (hardware.HardwareType == HardwareType.Motherboard || hardware.HardwareType == HardwareType.SuperIO)
            {
                foreach (ISensor sensor in hardware.Sensors)
                {
                    motherboardSensors.Add(sensor);
                }
            }

            if (hardware.HardwareType == HardwareType.Storage)
            {
                storageHardware.Add(hardware);
            }

            if (hardware.HardwareType == HardwareType.Memory && memoryHardware == null)
            {
                string identifier = hardware.Identifier.ToString();
                if (string.Equals(identifier, "/ram", StringComparison.OrdinalIgnoreCase) ||
                    hardware.Name.IndexOf("Total", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    memoryHardware = hardware;
                }
            }

            foreach (IHardware subHardware in hardware.SubHardware)
            {
                CollectHardware(subHardware, ref nvidiaGpu, ref fallbackGpu);
            }
        }

        private static bool LooksLikeIntegratedGpu(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            return name.IndexOf("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("Radeon Graphics", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("UHD Graphics", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("Iris", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string BuildFanIdentifier(string controlId)
        {
            int index = controlId.LastIndexOf("/control/", StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return "";
            }

            return controlId.Substring(0, index) + "/fan/" + controlId.Substring(index + "/control/".Length);
        }

        private static ISensor FindPairedFanSensor(IHardware hardware, int index)
        {
            if (hardware == null)
            {
                return null;
            }

            foreach (ISensor sensor in hardware.Sensors)
            {
                if (sensor.SensorType == SensorType.Fan && sensor.Index == index)
                {
                    return sensor;
                }
            }

            return null;
        }

        private static void RefreshLocked(bool checkFailSafe)
        {
            if (computer == null)
            {
                return;
            }

            try
            {
                computer.Accept(updateVisitor);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }

            if (checkFailSafe)
            {
                EvaluateFailSafeLocked();
            }

            Snapshot snapshot = new Snapshot();
            snapshot.builtAt = DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
            snapshot.hardware = BuildHardwareInfoLocked();
            snapshot.fans = BuildFanInfoLocked();
            snapshot.alerts = BuildAlerts(snapshot.hardware, snapshot.fans);
            latestSnapshot = snapshot;
        }

        private static void EvaluateFailSafeLocked()
        {
            if (string.Equals(activeMode, "default", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(activeMode, "cooling", StringComparison.OrdinalIgnoreCase))
            {
                consecutiveTempBreach = 0;
                return;
            }

            double? cpuTemp = ReadCpuTctl();
            double? gpuTemp = ReadGpuCoreTemp();
            bool tooHot = (cpuTemp.HasValue && cpuTemp.Value >= 82.0) ||
                          (gpuTemp.HasValue && gpuTemp.Value >= 78.0);

            if (!tooHot)
            {
                consecutiveTempBreach = 0;
                return;
            }

            consecutiveTempBreach++;
            if (consecutiveTempBreach < 3)
            {
                return;
            }

            RestoreAllDefaultsLocked();
            activeMode = "default";
            failSafeTriggered = true;
            failSafeReason = "连续 3 次检测到 " + DescribeTemperatures(cpuTemp, gpuTemp) +
                             " 超过安全阈值，已自动恢复全部 BIOS 默认控制。";
            consecutiveTempBreach = 0;
            SaveConfig();
            ShowBalloon("FanDesk 高温保护已触发", failSafeReason, ToolTipIcon.Warning);
        }

        private static string DescribeTemperatures(double? cpuTemp, double? gpuTemp)
        {
            List<string> parts = new List<string>();
            if (cpuTemp.HasValue)
            {
                parts.Add(string.Format(CultureInfo.InvariantCulture, "CPU {0:0.0}°C", cpuTemp.Value));
            }
            if (gpuTemp.HasValue)
            {
                parts.Add(string.Format(CultureInfo.InvariantCulture, "GPU {0:0.0}°C", gpuTemp.Value));
            }

            if (parts.Count == 0)
            {
                return "温度读数";
            }

            return string.Join(" / ", parts.ToArray());
        }

        private static void RestoreAllDefaultsLocked()
        {
            foreach (FanBinding binding in fanBindings)
            {
                try
                {
                    binding.Control.SetDefault();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex.ToString());
                }
            }
        }

        private static HardwareInfo BuildHardwareInfoLocked()
        {
            HardwareInfo info = new HardwareInfo();

            if (cpuHardware != null)
            {
                info.cpu.name = cpuHardware.Name;
            }
            else
            {
                info.cpu.name = "未知 CPU";
            }
            info.cpu.tempTctl = Round1(ReadCpuTctl());
            ISensor ccdSensor = FindSensor(cpuHardware, SensorType.Temperature, "CCD1 (Tdie)", "CCD1 (Tctl/Tdie)", "CCD1");
            info.cpu.tempCcd = Round1(SensorValue(ccdSensor));
            info.cpu.powerW = Round1(SensorValue(FindSensor(cpuHardware, SensorType.Power, "Package", "CPU Package", "Package Power")));
            info.cpu.loadPct = Round1(SensorValue(FindSensor(cpuHardware, SensorType.Load, "CPU Total", "Total CPU", "Total")));

            if (gpuHardware != null)
            {
                info.gpu.name = gpuHardware.Name;
            }
            else
            {
                info.gpu.name = "未检测到独立显卡";
            }
            info.gpu.tempCore = Round1(ReadGpuCoreTemp());
            info.gpu.tempHotSpot = Round1(SensorValue(FindSensor(gpuHardware, SensorType.Temperature, "GPU Hot Spot", "Hot Spot")));
            info.gpu.powerW = Round1(SensorValue(FindSensor(gpuHardware, SensorType.Power, "GPU Package", "GPU Power", "GPU Power Total")));
            info.gpu.loadPct = Round1(SensorValue(FindSensor(gpuHardware, SensorType.Load, "GPU Core", "GPU Total", "GPU")));

            double? gpuMemoryUsedMb = SensorValue(FindSensor(gpuHardware, SensorType.SmallData, "GPU Memory Used", "D3D Dedicated Memory Used"));
            double? gpuMemoryTotalMb = SensorValue(FindSensor(gpuHardware, SensorType.SmallData, "GPU Memory Total", "D3D Dedicated Memory Total"));
            if (gpuMemoryUsedMb.HasValue)
            {
                info.gpu.memoryUsedGb = Round1(Math.Max(0.0, gpuMemoryUsedMb.Value) / 1024.0);
            }
            if (gpuMemoryTotalMb.HasValue && gpuMemoryTotalMb.Value > 0)
            {
                info.gpu.memoryTotalGb = Round1(gpuMemoryTotalMb.Value / 1024.0);
            }

            // FindSensor 带子串兜底；只有 "GPU Memory Controller" 的机器上会被误判为显存占用率，
            // 因此这里必须精确匹配 "GPU Memory"。
            double? gpuMemoryLoadPct = SensorValue(FindSensorExact(gpuHardware, SensorType.Load, "GPU Memory"));
            if (!gpuMemoryLoadPct.HasValue &&
                gpuMemoryUsedMb.HasValue && gpuMemoryTotalMb.HasValue && gpuMemoryTotalMb.Value > 0)
            {
                gpuMemoryLoadPct = gpuMemoryUsedMb.Value / gpuMemoryTotalMb.Value * 100.0;
            }
            if (gpuMemoryLoadPct.HasValue)
            {
                info.gpu.memoryLoadPct = Round1(Math.Min(100.0, Math.Max(0.0, gpuMemoryLoadPct.Value)));
            }

            if (motherboardHardware != null)
            {
                info.motherboard.name = motherboardHardware.Name;
            }
            else
            {
                info.motherboard.name = "未知主板";
            }
            info.motherboard.tempSystem = Round1(SensorValue(FindSensor(motherboardSensors, SensorType.Temperature, "System", "Mainboard")));
            info.motherboard.tempVrm = Round1(SensorValue(FindSensor(motherboardSensors, SensorType.Temperature, "VRM MOS", "VRM", "MOS")));
            info.motherboard.tempSocket = Round1(SensorValue(FindSensor(motherboardSensors, SensorType.Temperature, "CPU Socket", "Socket")));

            double? memoryUsed = SensorValue(FindSensor(memoryHardware, SensorType.Data, "Memory Used", "Used Memory"));
            double? memoryAvailable = SensorValue(FindSensor(memoryHardware, SensorType.Data, "Memory Available", "Available Memory"));
            info.memory.usedGb = Round1(memoryUsed);
            if (memoryUsed.HasValue && memoryAvailable.HasValue)
            {
                info.memory.totalGb = Round1(memoryUsed.Value + memoryAvailable.Value);
            }
            info.memory.loadPct = Round1(SensorValue(FindSensor(memoryHardware, SensorType.Load, "Memory", "Memory Load")));

            foreach (IHardware hardware in storageHardware)
            {
                ISensor temperatureSensor = FindSensor(hardware, SensorType.Temperature, "Temperature");
                double? temperature = SensorValue(temperatureSensor);
                double? freeGb;
                double? totalGb;
                double? usedPct;
                ReadStorageCapacity(hardware, out freeGb, out totalGb, out usedPct);
                if (!temperature.HasValue && !totalGb.HasValue)
                {
                    continue;
                }

                StorageInfo storage = new StorageInfo();
                storage.name = hardware.Name;
                storage.tempC = Round1(temperature);
                storage.freeGb = freeGb;
                storage.totalGb = totalGb;
                storage.usedPct = usedPct;
                info.storages.Add(storage);
            }

            info.volumes = BuildLocalVolumes();

            return info;
        }

        private static void ReadStorageCapacity(IHardware hardware, out double? freeGb, out double? totalGb, out double? usedPct)
        {
            freeGb = null;
            totalGb = null;
            usedPct = null;

            try
            {
                PropertyInfo storageProperty = hardware.GetType().GetProperty("Storage", BindingFlags.Public | BindingFlags.Instance);
                if (storageProperty == null)
                {
                    return;
                }

                object storage = storageProperty.GetValue(hardware, null);
                if (storage == null)
                {
                    return;
                }

                double totalBytes = 0;
                double freeBytes = 0;
                bool hasDriveCapacity = false;

                PropertyInfo partitionsProperty = storage.GetType().GetProperty("Partitions", BindingFlags.Public | BindingFlags.Instance);
                if (partitionsProperty != null)
                {
                    IEnumerable partitions = partitionsProperty.GetValue(storage, null) as IEnumerable;
                    if (partitions != null)
                    {
                        foreach (object partition in partitions)
                        {
                            if (partition == null)
                            {
                                continue;
                            }

                            PropertyInfo letterProperty = partition.GetType().GetProperty("DriveLetter", BindingFlags.Public | BindingFlags.Instance);
                            if (letterProperty == null)
                            {
                                continue;
                            }

                            object letterValue = letterProperty.GetValue(partition, null);
                            if (!(letterValue is char))
                            {
                                continue;
                            }

                            char letter = (char)letterValue;
                            if (letter < 'A' || letter > 'Z')
                            {
                                continue;
                            }

                            try
                            {
                                DriveInfo drive = new DriveInfo(letter.ToString() + ":\\");
                                if (!drive.IsReady)
                                {
                                    continue;
                                }

                                long driveTotal = drive.TotalSize;
                                long driveFree = drive.AvailableFreeSpace;
                                if (driveTotal <= 0 || driveFree < 0)
                                {
                                    continue;
                                }

                                totalBytes += driveTotal;
                                freeBytes += driveFree;
                                hasDriveCapacity = true;
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine(ex.ToString());
                            }
                        }
                    }
                }

                if (!hasDriveCapacity)
                {
                    PropertyInfo totalProperty = storage.GetType().GetProperty("TotalSize", BindingFlags.Public | BindingFlags.Instance);
                    PropertyInfo freeProperty = storage.GetType().GetProperty("TotalFreeSize", BindingFlags.Public | BindingFlags.Instance);
                    double fallbackTotal = ToDouble(totalProperty == null ? null : totalProperty.GetValue(storage, null));
                    double fallbackFree = ToDouble(freeProperty == null ? null : freeProperty.GetValue(storage, null));
                    if (fallbackTotal > 0)
                    {
                        totalBytes = fallbackTotal;
                        freeBytes = fallbackFree > 0 ? fallbackFree : 0;
                    }
                }

                if (totalBytes <= 0)
                {
                    return;
                }

                const double bytesPerGb = 1073741824.0;
                double totalValue = Math.Round(totalBytes / bytesPerGb, 1, MidpointRounding.AwayFromZero);
                double freeValue = Math.Round(freeBytes / bytesPerGb, 1, MidpointRounding.AwayFromZero);
                if (freeValue < 0)
                {
                    freeValue = 0;
                }
                if (freeValue > totalValue)
                {
                    freeValue = totalValue;
                }

                totalGb = totalValue;
                freeGb = freeValue;
                usedPct = Math.Round(Math.Max(0.0, Math.Min(100.0, (1.0 - freeBytes / totalBytes) * 100.0)), 1, MidpointRounding.AwayFromZero);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }
        }

        private static double ToDouble(object value)
        {
            if (value == null)
            {
                return 0;
            }

            try
            {
                return Convert.ToDouble(value, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static List<VolumeInfo> BuildLocalVolumes()
        {
            List<VolumeInfo> volumes = new List<VolumeInfo>();
            DriveInfo[] drives;
            try
            {
                drives = DriveInfo.GetDrives();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
                return volumes;
            }

            foreach (DriveInfo drive in drives)
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                    {
                        continue;
                    }

                    long totalBytes = drive.TotalSize;
                    long freeBytes = drive.AvailableFreeSpace;
                    if (totalBytes <= 0 || freeBytes < 0)
                    {
                        continue;
                    }

                    string label = "";
                    try
                    {
                        label = drive.VolumeLabel;
                    }
                    catch (Exception)
                    {
                    }
                    if (label == null)
                    {
                        label = "";
                    }

                    VolumeInfo volume = new VolumeInfo();
                    volume.mount = drive.Name;
                    volume.label = label.Trim();
                    volume.totalGb = Math.Round(totalBytes / 1073741824.0, 1, MidpointRounding.AwayFromZero);
                    volume.freeGb = Math.Round(freeBytes / 1073741824.0, 1, MidpointRounding.AwayFromZero);
                    volume.usedGb = Math.Round(volume.totalGb - volume.freeGb, 1, MidpointRounding.AwayFromZero);
                    double usedPct = (1.0 - (freeBytes / (double)totalBytes)) * 100.0;
                    volume.usedPct = Math.Round(Math.Max(0.0, Math.Min(100.0, usedPct)), 1, MidpointRounding.AwayFromZero);
                    volumes.Add(volume);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex.ToString());
                }
            }

            volumes.Sort(delegate(VolumeInfo left, VolumeInfo right)
            {
                return string.Compare(left.mount, right.mount, StringComparison.OrdinalIgnoreCase);
            });

            return volumes;
        }

        private static List<FanInfo> BuildFanInfoLocked()
        {
            List<FanInfo> list = new List<FanInfo>();

            foreach (FanBinding binding in fanBindings)
            {
                FanInfo fan = new FanInfo();
                fan.controlId = binding.ControlId;
                fan.fanId = binding.FanId;
                fan.rawName = binding.ControlSensor.Name;
                fan.label = binding.Profile.Label;
                fan.role = binding.Profile.Role;
                fan.canStop = binding.Profile.CanStop;

                int effectiveMinPercent = binding.Profile.MinPercent;
                if (string.Equals(binding.Profile.Role, "gpu", StringComparison.OrdinalIgnoreCase))
                {
                    int driverMinimum = (int)Math.Round(binding.Control.MinSoftwareValue, MidpointRounding.AwayFromZero);
                    effectiveMinPercent = Math.Max(binding.Profile.MinPercent, driverMinimum);
                }
                fan.minPercent = effectiveMinPercent;
                fan.maxPercent = binding.Profile.MaxPercent;
                fan.noiseThreshold = binding.Profile.NoiseThreshold;
                fan.hint = binding.Profile.Hint;

                double? rpmValue = SensorValue(binding.FanSensor);
                int rpm = 0;
                if (rpmValue.HasValue && rpmValue.Value > 0)
                {
                    rpm = (int)Math.Round(rpmValue.Value, MidpointRounding.AwayFromZero);
                }
                fan.rpm = rpm;
                fan.connected = binding.Profile.Known || rpm > 0;

                ControlMode mode = binding.Control.ControlMode;
                fan.controlMode = mode == ControlMode.Undefined ? "Default" : mode.ToString();

                double displayPercent = 0;
                if (mode == ControlMode.Software)
                {
                    displayPercent = binding.Control.SoftwareValue;
                }
                else
                {
                    double? actualPercent = SensorValue(binding.ControlSensor);
                    if (actualPercent.HasValue)
                    {
                        displayPercent = actualPercent.Value;
                    }
                }

                if (displayPercent < 0)
                {
                    displayPercent = 0;
                }
                if (displayPercent > 100)
                {
                    displayPercent = 100;
                }
                fan.percent = (int)Math.Round(displayPercent, MidpointRounding.AwayFromZero);

                list.Add(fan);
            }

            return list;
        }

        private static List<AlertInfo> BuildAlerts(HardwareInfo hardware, List<FanInfo> fans)
        {
            List<AlertInfo> alerts = new List<AlertInfo>();

            if (failSafeTriggered)
            {
                alerts.Add(CreateAlert("danger", "高温保护已触发", failSafeReason));
            }

            double? cpuTemp = hardware.cpu.tempTctl;
            double? gpuTemp = hardware.gpu.tempCore;

            if ((cpuTemp.HasValue && cpuTemp.Value >= 82.0) || (gpuTemp.HasValue && gpuTemp.Value >= 78.0))
            {
                List<string> parts = new List<string>();
                if (cpuTemp.HasValue && cpuTemp.Value >= 82.0)
                {
                    parts.Add(string.Format(CultureInfo.InvariantCulture, "CPU {0:0.0}°C", cpuTemp.Value));
                }
                if (gpuTemp.HasValue && gpuTemp.Value >= 78.0)
                {
                    parts.Add(string.Format(CultureInfo.InvariantCulture, "GPU {0:0.0}°C", gpuTemp.Value));
                }
                alerts.Add(CreateAlert("danger", "温度过高",
                    string.Join(" / ", parts.ToArray()) + " 已超过安全阈值，请立即检查散热与环境温度。"));
            }

            if (cpuTemp.HasValue && cpuTemp.Value >= 72.0 && cpuTemp.Value < 82.0)
            {
                alerts.Add(CreateAlert("warn", "CPU 温度偏高",
                    string.Format(CultureInfo.InvariantCulture, "CPU 当前 {0:0.0}°C，建议提高风扇转速或检查散热器。", cpuTemp.Value)));
            }

            if (gpuTemp.HasValue && gpuTemp.Value >= 70.0 && gpuTemp.Value < 78.0)
            {
                alerts.Add(CreateAlert("warn", "GPU 温度偏高",
                    string.Format(CultureInfo.InvariantCulture, "GPU 当前 {0:0.0}°C，建议提高机箱进排风效率。", gpuTemp.Value)));
            }

            if (hardware.motherboard.tempVrm.HasValue && hardware.motherboard.tempVrm.Value >= 80.0)
            {
                alerts.Add(CreateAlert("warn", "主板供电温度偏高",
                    string.Format(CultureInfo.InvariantCulture, "VRM MOS 当前 {0:0.0}°C，请加强机箱风道。", hardware.motherboard.tempVrm.Value)));
            }

            List<string> hotStorages = new List<string>();
            foreach (StorageInfo storage in hardware.storages)
            {
                if (storage.tempC.HasValue && storage.tempC.Value >= 60.0)
                {
                    hotStorages.Add(string.Format(CultureInfo.InvariantCulture, "{0} {1:0.0}°C", storage.name, storage.tempC.Value));
                }
            }
            if (hotStorages.Count > 0)
            {
                alerts.Add(CreateAlert("warn", "硬盘温度偏高",
                    string.Join("；", hotStorages.ToArray()) + "，建议增加硬盘位风量。"));
            }

            foreach (VolumeInfo volume in hardware.volumes)
            {
                double freePct = 100.0 - volume.usedPct;
                if (volume.usedPct > 92.0)
                {
                    alerts.Add(CreateAlert("danger", "磁盘空间严重不足",
                        string.Format(CultureInfo.InvariantCulture,
                            "{0} 剩余空间不足：仅剩 {1:0.0} GB（{2:0.0}%），请尽快清理。",
                            volume.mount, volume.freeGb, freePct)));
                }
                else if (volume.usedPct > 85.0)
                {
                    alerts.Add(CreateAlert("warn", "磁盘空间不足",
                        string.Format(CultureInfo.InvariantCulture,
                            "{0} 剩余空间不足：仅剩 {1:0.0} GB（{2:0.0}%）。",
                            volume.mount, volume.freeGb, freePct)));
                }
            }

            FanInfo cpuFan = null;
            foreach (FanInfo fan in fans)
            {
                if (string.Equals(fan.role, "cpu", StringComparison.OrdinalIgnoreCase))
                {
                    cpuFan = fan;
                    break;
                }
            }
            if (cpuFan != null && cpuFan.connected && cpuFan.rpm <= 0)
            {
                alerts.Add(CreateAlert("danger", "CPU 风扇停转",
                    "CPU 风扇转速为 0 RPM，存在过热风险，请立即检查风扇接线或更换散热器。"));
            }

            foreach (FanInfo fan in fans)
            {
                if (!fan.connected || !fan.noiseThreshold.HasValue || fan.rpm <= 0)
                {
                    continue;
                }
                if (fan.percent < fan.noiseThreshold.Value)
                {
                    continue;
                }

                alerts.Add(CreateAlert("warn", fan.label + " 噪音偏高",
                    string.Format(CultureInfo.InvariantCulture,
                        "{0} 当前 {1}% / {2} RPM，已达到 {3}% 噪音线，可适当降低转速。",
                        fan.label, fan.percent, fan.rpm, fan.noiseThreshold.Value)));
            }

            if (alerts.Count == 0)
            {
                alerts.Add(CreateAlert("ok", "全部硬件与风扇运行正常", "未检测到温度、转速或供电异常。"));
            }

            return alerts;
        }

        private static AlertInfo CreateAlert(string level, string title, string detail)
        {
            AlertInfo alert = new AlertInfo();
            alert.level = level;
            alert.title = title;
            alert.detail = detail;
            return alert;
        }

        private static double? ReadCpuTctl()
        {
            ISensor sensor = FindSensor(cpuHardware, SensorType.Temperature, "Core (Tctl/Tdie)", "Core (Tctl)", "Tctl/Tdie");
            if (sensor == null)
            {
                sensor = FindSensor(motherboardSensors, SensorType.Temperature, "CPU");
            }
            return SensorValue(sensor);
        }

        private static double? ReadGpuCoreTemp()
        {
            return SensorValue(FindSensor(gpuHardware, SensorType.Temperature, "GPU Core"));
        }

        private static ISensor FindSensor(IHardware hardware, SensorType type, params string[] names)
        {
            if (hardware == null)
            {
                return null;
            }

            return FindSensorInList(hardware.Sensors, type, names);
        }

        private static ISensor FindSensor(IEnumerable<ISensor> sensors, SensorType type, params string[] names)
        {
            if (sensors == null)
            {
                return null;
            }

            return FindSensorInList(sensors, type, names);
        }

        private static ISensor FindSensorExact(IHardware hardware, SensorType type, string name)
        {
            if (hardware == null)
            {
                return null;
            }

            foreach (ISensor sensor in hardware.Sensors)
            {
                if (sensor.SensorType == type && string.Equals(sensor.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return sensor;
                }
            }

            return null;
        }

        private static ISensor FindSensorInList(IEnumerable<ISensor> sensors, SensorType type, string[] names)
        {
            List<ISensor> all = new List<ISensor>();
            foreach (ISensor sensor in sensors)
            {
                all.Add(sensor);
            }

            for (int nameIndex = 0; nameIndex < names.Length; nameIndex++)
            {
                string wanted = names[nameIndex];
                for (int sensorIndex = 0; sensorIndex < all.Count; sensorIndex++)
                {
                    ISensor sensor = all[sensorIndex];
                    if (sensor.SensorType == type && string.Equals(sensor.Name, wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        return sensor;
                    }
                }
            }

            for (int nameIndex = 0; nameIndex < names.Length; nameIndex++)
            {
                string wanted = names[nameIndex];
                for (int sensorIndex = 0; sensorIndex < all.Count; sensorIndex++)
                {
                    ISensor sensor = all[sensorIndex];
                    if (sensor.SensorType == type && sensor.Name.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return sensor;
                    }
                }
            }

            return null;
        }

        private static double? SensorValue(ISensor sensor)
        {
            if (sensor == null)
            {
                return null;
            }

            float? value = sensor.Value;
            if (!value.HasValue)
            {
                return null;
            }

            float actual = value.Value;
            if (float.IsNaN(actual) || float.IsInfinity(actual))
            {
                return null;
            }

            return actual;
        }

        private static double? Round1(double? value)
        {
            if (!value.HasValue)
            {
                return null;
            }

            return Math.Round(value.Value, 1, MidpointRounding.AwayFromZero);
        }

        private static FanProfile GetProfile(string controlId, string rawName, HardwareType hardwareType)
        {
            FanProfile known;
            if (knownProfiles.TryGetValue(controlId, out known))
            {
                return known;
            }

            string role = "case";
            bool canStop = false;
            int minPercent = 25;
            string hint = "未识别通道（防误停保护，最低 25%）";

            if (ContainsIgnoreCase(rawName, "Pump") ||
                ContainsIgnoreCase(rawName, "AIO") ||
                ContainsIgnoreCase(rawName, "Water"))
            {
                role = "pump";
                minPercent = 30;
                hint = "水泵防干烧保护，最低 30%";
            }
            else if (ContainsIgnoreCase(rawName, "CPU"))
            {
                role = "cpu";
                hint = "防过热保护，最低 25%";
            }
            else if (hardwareType == HardwareType.GpuNvidia || hardwareType == HardwareType.GpuAmd ||
                     hardwareType == HardwareType.GpuIntel)
            {
                role = "gpu";
                canStop = true;
                minPercent = 0;
                hint = "手动调速或交还驱动自动控制";
            }
            else if (ContainsIgnoreCase(rawName, "System Fan") ||
                     ContainsIgnoreCase(rawName, "Chassis") ||
                     ContainsIgnoreCase(rawName, "Case") ||
                     ContainsIgnoreCase(rawName, "Sys Fan") ||
                     ContainsIgnoreCase(rawName, "SysFan") ||
                     ContainsIgnoreCase(rawName, "AUX"))
            {
                role = "case";
                canStop = true;
                minPercent = 0;
                hint = "机箱风扇";
            }

            string label = string.IsNullOrEmpty(rawName) ? "风扇" : rawName;
            return new FanProfile(label, role, canStop, minPercent, 100, null, hint, false);
        }

        private static bool ContainsIgnoreCase(string value, string search)
        {
            return !string.IsNullOrEmpty(value) &&
                   value.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static int GetKnownFanOrder(string controlId)
        {
            FanProfileConfig config;
            if (controlId != null && fanProfiles.TryGetValue(controlId, out config) && config.order >= 0)
            {
                return config.order;
            }
            return -1;
        }

        private static void ApplyPresetLocked(string mode)
        {
            ApplyPresetLocked(mode, true);
        }

        private static void ApplyPresetLocked(string mode, bool saveAfter)
        {
            if (mode == null)
            {
                throw new ArgumentNullException("mode");
            }

            mode = mode.ToLowerInvariant();
            if (!IsKnownMode(mode))
            {
                throw new ArgumentException("未知模式：" + mode);
            }

            if (string.Equals(mode, "custom", StringComparison.OrdinalIgnoreCase) && !customPresetSaved)
            {
                throw new InvalidOperationException("尚未保存自定义预设，请先调整风扇并保存。");
            }

            RestoreAllDefaultsLocked();

            if (string.Equals(mode, "silent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mode, "balanced", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mode, "cooling", StringComparison.OrdinalIgnoreCase))
            {
                ApplyConfiguredPresetLocked(mode);
            }
            else if (string.Equals(mode, "custom", StringComparison.OrdinalIgnoreCase))
            {
                foreach (KeyValuePair<string, int> pair in customPreset)
                {
                    TrySetPresetPercentLocked(pair.Key, pair.Value);
                }
            }

            activeMode = mode;
            manualTargets.Clear();
            if (string.Equals(mode, "default", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mode, "cooling", StringComparison.OrdinalIgnoreCase))
            {
                failSafeTriggered = false;
                failSafeReason = "";
                consecutiveTempBreach = 0;
            }
            if (saveAfter)
            {
                SaveConfig();
            }
        }

        private static void ApplyManualTargetsLocked(Dictionary<string, int> targets)
        {
            if (targets != null)
            {
                foreach (KeyValuePair<string, int> pair in targets)
                {
                    FanBinding binding;
                    if (string.IsNullOrEmpty(pair.Key) || !fanBindingsById.TryGetValue(pair.Key, out binding))
                    {
                        continue;
                    }

                    try
                    {
                        if (string.Equals(binding.Profile.Role, "gpu", StringComparison.OrdinalIgnoreCase) &&
                            pair.Value <= 0)
                        {
                            StopGpuFan(binding);
                        }
                        else
                        {
                            binding.Control.SetSoftware(ClampPercent(
                                pair.Value, binding.Profile.MinPercent, binding.Profile.MaxPercent));
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine(ex.ToString());
                    }
                }
            }

            CaptureManualTargetsLocked();
            activeMode = HasSoftwareControlsLocked() ? "manual" : "default";
        }

        private static void RestoreModeLocked(string targetMode, Dictionary<string, int> savedManual, bool saveAfter)
        {
            string mode = string.IsNullOrEmpty(targetMode) ? "default" : targetMode.ToLowerInvariant();

            if (string.Equals(mode, "silent", StringComparison.Ordinal) ||
                string.Equals(mode, "balanced", StringComparison.Ordinal) ||
                string.Equals(mode, "cooling", StringComparison.Ordinal))
            {
                ApplyPresetLocked(mode, saveAfter);
                return;
            }

            if (string.Equals(mode, "custom", StringComparison.Ordinal) &&
                customPresetSaved && customPreset.Count > 0)
            {
                ApplyPresetLocked("custom", saveAfter);
                return;
            }

            if (string.Equals(mode, "manual", StringComparison.Ordinal) &&
                savedManual != null && savedManual.Count > 0)
            {
                ApplyManualTargetsLocked(savedManual);
                if (saveAfter)
                {
                    SaveConfig();
                }
                return;
            }

            activeMode = "default";
            manualTargets.Clear();
            if (saveAfter)
            {
                SaveConfig();
            }
        }

        private static void ApplyConfiguredPresetLocked(string mode)
        {
            PresetConfig preset;
            if (presetConfigs.TryGetValue(mode, out preset) && preset.targets != null && preset.targets.Count > 0)
            {
                foreach (KeyValuePair<string, int> pair in preset.targets)
                {
                    TrySetPresetPercentLocked(pair.Key, pair.Value);
                }
                return;
            }

            bool silent = string.Equals(mode, "silent", StringComparison.OrdinalIgnoreCase);
            bool balanced = string.Equals(mode, "balanced", StringComparison.OrdinalIgnoreCase);
            bool cooling = string.Equals(mode, "cooling", StringComparison.OrdinalIgnoreCase);

            foreach (FanBinding binding in fanBindings)
            {
                string role = binding.Profile.Role;
                int targetPercent = -1;

                if (silent)
                {
                    if (string.Equals(role, "case", StringComparison.OrdinalIgnoreCase) && binding.Profile.CanStop)
                    {
                        targetPercent = 40;
                    }
                }
                else if (balanced)
                {
                    if (string.Equals(role, "case", StringComparison.OrdinalIgnoreCase) && binding.Profile.CanStop)
                    {
                        targetPercent = 55;
                    }
                }
                else if (cooling)
                {
                    if (string.Equals(role, "case", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(role, "cpu", StringComparison.OrdinalIgnoreCase))
                    {
                        targetPercent = 80;
                    }
                    else if (string.Equals(role, "gpu", StringComparison.OrdinalIgnoreCase))
                    {
                        targetPercent = 70;
                    }
                }

                if (targetPercent >= 0)
                {
                    TrySetPresetPercentLocked(binding.ControlId, targetPercent);
                }
            }
        }

        private static bool IsKnownMode(string mode)
        {
            return string.Equals(mode, "default", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(mode, "silent", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(mode, "balanced", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(mode, "cooling", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(mode, "custom", StringComparison.OrdinalIgnoreCase);
        }

        private static void TrySetPresetPercentLocked(string controlId, int percent)
        {
            FanBinding binding;
            if (!fanBindingsById.TryGetValue(controlId, out binding))
            {
                return;
            }

            try
            {
                SetPresetPercent(binding, percent);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }
        }

        private static void SetPresetPercent(FanBinding binding, int percent)
        {
            string role = binding.Profile.Role;

            if (string.Equals(role, "pump", StringComparison.OrdinalIgnoreCase) || !binding.Profile.CanStop)
            {
                binding.Control.SetSoftware(ClampPercent(percent, binding.Profile.MinPercent, binding.Profile.MaxPercent));
                return;
            }

            if (string.Equals(role, "cpu", StringComparison.OrdinalIgnoreCase))
            {
                int minimum = binding.Profile.MinPercent > 25 ? binding.Profile.MinPercent : 25;
                binding.Control.SetSoftware(ClampPercent(percent, minimum, 100));
                return;
            }

            if (string.Equals(role, "gpu", StringComparison.OrdinalIgnoreCase))
            {
                if (percent <= 0)
                {
                    binding.Control.SetDefault();
                    return;
                }

                int minimum = binding.Profile.MinPercent;
                int driverMinimum = (int)Math.Round(binding.Control.MinSoftwareValue, MidpointRounding.AwayFromZero);
                if (driverMinimum > minimum)
                {
                    minimum = driverMinimum;
                }
                int maximum = binding.Profile.MaxPercent;
                if (maximum < minimum)
                {
                    maximum = minimum;
                }
                binding.Control.SetSoftware(ClampPercent(percent, minimum, maximum));
                return;
            }

            binding.Control.SetSoftware(ClampPercent(percent, binding.Profile.MinPercent, binding.Profile.MaxPercent));
        }

        private static string ApplyFanOperationLocked(FanBinding binding, string action, int percent, bool hasPercent)
        {
            string role = binding.Profile.Role;
            string actualAction = action == null ? "" : action.ToLowerInvariant();

            try
            {
                if (string.Equals(actualAction, "default", StringComparison.OrdinalIgnoreCase))
                {
                    binding.Control.SetDefault();
                }
                else if (string.Equals(actualAction, "stop", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(role, "cpu", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(role, "pump", StringComparison.OrdinalIgnoreCase) ||
                        !binding.Profile.CanStop)
                    {
                        return "该风扇受保护，不允许停转。";
                    }

                    if (string.Equals(role, "gpu", StringComparison.OrdinalIgnoreCase))
                    {
                        StopGpuFan(binding);
                    }
                    else
                    {
                        binding.Control.SetSoftware(0f);
                    }
                }
                else if (string.Equals(actualAction, "set", StringComparison.OrdinalIgnoreCase))
                {
                    if (!hasPercent)
                    {
                        return "缺少 percent 参数。";
                    }

                    if (string.Equals(role, "pump", StringComparison.OrdinalIgnoreCase) || !binding.Profile.CanStop)
                    {
                        binding.Control.SetSoftware(ClampPercent(percent, binding.Profile.MinPercent, binding.Profile.MaxPercent));
                    }
                    else if (string.Equals(role, "cpu", StringComparison.OrdinalIgnoreCase))
                    {
                        binding.Control.SetSoftware(ClampPercent(percent, binding.Profile.MinPercent, binding.Profile.MaxPercent));
                    }
                    else if (string.Equals(role, "gpu", StringComparison.OrdinalIgnoreCase))
                    {
                        if (percent <= 0)
                        {
                            StopGpuFan(binding);
                        }
                        else
                        {
                            int minimum = binding.Profile.MinPercent;
                            int driverMinimum = (int)Math.Round(binding.Control.MinSoftwareValue, MidpointRounding.AwayFromZero);
                            if (driverMinimum > minimum)
                            {
                                minimum = driverMinimum;
                            }
                            int maximum = binding.Profile.MaxPercent;
                            if (maximum < minimum)
                            {
                                maximum = minimum;
                            }
                            binding.Control.SetSoftware(ClampPercent(percent, minimum, maximum));
                        }
                    }
                    else
                    {
                        binding.Control.SetSoftware(ClampPercent(percent, binding.Profile.MinPercent, binding.Profile.MaxPercent));
                    }
                }
                else
                {
                    return "未知操作：" + action;
                }
            }
            catch (Exception ex)
            {
                return "风扇控制失败：" + ex.Message;
            }

            activeMode = HasSoftwareControlsLocked() ? "manual" : "default";
            CaptureManualTargetsLocked();
            failSafeTriggered = false;
            failSafeReason = "";
            SaveConfig();
            return null;
        }

        private static void StopGpuFan(FanBinding binding)
        {
            if (binding.Control.MinSoftwareValue > 0f)
            {
                binding.Control.SetDefault();
            }
            else
            {
                binding.Control.SetSoftware(0f);
            }
        }

        private static bool HasSoftwareControlsLocked()
        {
            foreach (FanBinding binding in fanBindings)
            {
                if (binding.Control.ControlMode == ControlMode.Software)
                {
                    return true;
                }
            }
            return false;
        }

        private static void CaptureManualTargetsLocked()
        {
            manualTargets.Clear();
            foreach (FanBinding binding in fanBindings)
            {
                if (binding.Control.ControlMode != ControlMode.Software)
                {
                    continue;
                }

                int value = (int)Math.Round(binding.Control.SoftwareValue, MidpointRounding.AwayFromZero);
                manualTargets[binding.ControlId] = ClampPercent(value, 0, 100);
            }
        }

        private static int ClampPercent(int value, int minimum, int maximum)
        {
            if (minimum < 0)
            {
                minimum = 0;
            }
            if (maximum > 100)
            {
                maximum = 100;
            }
            if (maximum < minimum)
            {
                maximum = minimum;
            }
            if (value < minimum)
            {
                return minimum;
            }
            if (value > maximum)
            {
                return maximum;
            }
            return value;
        }

        private static bool SaveCustomPresetLocked()
        {
            Dictionary<string, int> saved = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (FanBinding binding in fanBindings)
            {
                if (binding.Control.ControlMode != ControlMode.Software)
                {
                    continue;
                }

                int value = (int)Math.Round(binding.Control.SoftwareValue, MidpointRounding.AwayFromZero);
                saved[binding.ControlId] = ClampPercent(value, 0, 100);
            }

            if (saved.Count == 0)
            {
                return false;
            }

            customPreset = saved;
            customPresetSaved = true;
            activeMode = "custom";
            manualTargets.Clear();
            failSafeTriggered = false;
            failSafeReason = "";
            SaveConfig();
            return true;
        }

        private static StatusPayload BuildStatusPayload()
        {
            Snapshot snapshot = latestSnapshot;
            if (snapshot == null)
            {
                return null;
            }

            StatusPayload payload = new StatusPayload();
            payload.timestamp = snapshot.builtAt;
            payload.isAdmin = isAdmin;
            payload.pawnIoInstalled = pawnIoInstalled;
            payload.activeMode = activeMode;
            payload.theme = theme;
            payload.failSafeTriggered = failSafeTriggered;
            payload.failSafeReason = failSafeReason;
            payload.alerts = snapshot.alerts;
            payload.hardware = snapshot.hardware;
            payload.fans = snapshot.fans;
            payload.presets = BuildPresets(customPresetSaved);
            payload.remoteHosts = remoteHosts;
            payload.localHostName = localHostName;
            payload.executablePath = executablePath;

            // 采样热路径只读取缓存，避免每 1.5 秒调用一次 Task Scheduler COM。
            AutoStartInfo currentAutoStart = cachedAutoStart;
            AutoStartInfo autoStartCopy = new AutoStartInfo();
            autoStartCopy.enabled = currentAutoStart.enabled;
            autoStartCopy.noTray = currentAutoStart.noTray;
            payload.autoStart = autoStartCopy;
            return payload;
        }

        private static Dictionary<string, object> BuildPresets(bool saved)
        {
            Dictionary<string, object> presets = new Dictionary<string, object>();

            Dictionary<string, object> item = new Dictionary<string, object>();
            item["label"] = "BIOS 默认";
            item["desc"] = "全部交还主板与显卡自动控制";
            presets["default"] = item;

            presets["silent"] = BuildPresetEntry("silent", "静音模式",
                "降低可调机箱风扇转速，CPU 与显卡保持自动");
            presets["balanced"] = BuildPresetEntry("balanced", "均衡模式",
                "机箱风扇中低速均衡，CPU 与显卡保持自动");
            presets["cooling"] = BuildPresetEntry("cooling", "强冷散热",
                "提高全部风扇转速以强化高负载散热");

            item = new Dictionary<string, object>();
            item["label"] = "我的预设";
            item["desc"] = "已保存的自定义转速组合";
            item["saved"] = saved;
            presets["custom"] = item;

            return presets;
        }

        private static Dictionary<string, object> BuildPresetEntry(string mode, string defaultLabel, string defaultDesc)
        {
            string label = defaultLabel;
            string desc = defaultDesc;
            PresetConfig preset;
            if (presetConfigs.TryGetValue(mode, out preset))
            {
                if (!string.IsNullOrEmpty(preset.label))
                {
                    label = preset.label;
                }
                if (!string.IsNullOrEmpty(preset.desc))
                {
                    desc = preset.desc;
                }
            }

            Dictionary<string, object> item = new Dictionary<string, object>();
            item["label"] = label;
            item["desc"] = desc;
            return item;
        }

        private static void StartHttpServer()
        {
            for (int i = 0; i < PortSearchCount; i++)
            {
                int candidate = FirstPort + i;
                HttpListener listener = new HttpListener();
                listener.Prefixes.Add("http://127.0.0.1:" + candidate.ToString(CultureInfo.InvariantCulture) + "/");
                try
                {
                    listener.Start();
                    httpListener = listener;
                    port = candidate;
                    break;
                }
                catch (Exception)
                {
                    try
                    {
                        listener.Close();
                    }
                    catch (Exception)
                    {
                    }
                }
            }

            if (httpListener == null)
            {
                throw new InvalidOperationException("无法在 48271-48290 端口范围内启动本地 HTTP 服务。");
            }

            Thread serverThread = new Thread(ServerLoop);
            serverThread.IsBackground = true;
            serverThread.Name = "FanDeskHttpServer";
            serverThread.Start();
        }

        private static string BuildPortFileContent()
        {
            return port.ToString(CultureInfo.InvariantCulture) + ":" + apiToken;
        }

        private static string ReadPortFileContent(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    return File.ReadAllText(path, Encoding.UTF8).Trim();
                }
            }
            catch (Exception)
            {
            }
            return "";
        }

        private static string ResolveExecutablePath()
        {
            try
            {
                using (Process currentProcess = Process.GetCurrentProcess())
                {
                    if (currentProcess.MainModule != null)
                    {
                        string processPath = currentProcess.MainModule.FileName;
                        if (!string.IsNullOrEmpty(processPath))
                        {
                            return processPath;
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            try
            {
                string assemblyPath = Assembly.GetExecutingAssembly().Location;
                if (!string.IsNullOrEmpty(assemblyPath))
                {
                    return assemblyPath;
                }
            }
            catch (Exception)
            {
            }

            return "";
        }

        private static void WriteAutoStartStateFile(bool enabled)
        {
            try
            {
                Directory.CreateDirectory(userRuntimeDir);
                File.WriteAllText(userAutoStartStateFile, enabled ? "1" : "0", new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }
        }

        private static void RefreshAutoStartCache()
        {
            AutoStartInfo info;
            try
            {
                info = QueryAutoStartInfo();
            }
            catch (Exception ex)
            {
                // COM 临时故障时保留上次有效缓存，避免把 autostart.state 覆盖成 0。
                Debug.WriteLine(ex.ToString());
                return;
            }

            cachedAutoStart = info;
            WriteAutoStartStateFile(info.enabled);
        }

        private static AutoStartInfo QueryAutoStartInfo()
        {
            AutoStartInfo info = new AutoStartInfo();
            object service = null;
            object folder = null;
            object task = null;
            object definition = null;
            object actions = null;
            object action = null;
            try
            {
                Type serviceType = Type.GetTypeFromProgID("Schedule.Service");
                if (serviceType == null)
                {
                    return info;
                }

                service = Activator.CreateInstance(serviceType);
                ComCall(service, "Connect", Type.Missing, Type.Missing, Type.Missing, Type.Missing);
                folder = ComCall(service, "GetFolder", "\\");

                try
                {
                    task = ComCall(folder, "GetTask", AutoStartTaskName);
                }
                catch (FileNotFoundException)
                {
                    return info;
                }
                catch (COMException ex)
                {
                    if (ex.ErrorCode == unchecked((int)0x80070002))
                    {
                        return info;
                    }
                    throw;
                }

                // 任务存在但可能已被禁用；读取失败时按“可用”处理。
                try
                {
                    object enabledValue = ComGet(task, "Enabled");
                    info.enabled = !(enabledValue is bool) || (bool)enabledValue;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex.ToString());
                    info.enabled = true;
                }
                if (!info.enabled)
                {
                    return info;
                }

                // 读取失败（偶发 COM 异常）时保留 enabled = true，不把已存在任务误判为未开启。
                try
                {
                    definition = ComGet(task, "Definition");
                    actions = ComGet(definition, "Actions");
                    int actionCount = Convert.ToInt32(ComGet(actions, "Count"), CultureInfo.InvariantCulture);
                    if (actionCount > 0)
                    {
                        action = ComGet(actions, "Item", 1);
                        string arguments = Convert.ToString(ComGet(action, "Arguments"), CultureInfo.InvariantCulture);
                        info.noTray = arguments != null &&
                            arguments.IndexOf("--no-tray", StringComparison.OrdinalIgnoreCase) >= 0;

                        string actionPath = Convert.ToString(ComGet(action, "Path"), CultureInfo.InvariantCulture);
                        if (!string.IsNullOrEmpty(executablePath) &&
                            !IsSameExecutablePath(executablePath, actionPath))
                        {
                            // 任务指向旧目录的 FanDesk.exe，视为不可用，避免插件反复拉起失败。
                            info.enabled = false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex.ToString());
                }

                return info;
            }
            finally
            {
                ReleaseCom(action);
                ReleaseCom(actions);
                ReleaseCom(definition);
                ReleaseCom(task);
                ReleaseCom(folder);
                ReleaseCom(service);
            }
        }

        private static bool IsSameExecutablePath(string left, string right)
        {
            string normalizedLeft = TrimQuotedPath(left);
            string normalizedRight = TrimQuotedPath(right);
            if (normalizedLeft.Length == 0 || normalizedRight.Length == 0)
            {
                return true;
            }

            try
            {
                return string.Equals(
                    Path.GetFullPath(normalizedLeft),
                    Path.GetFullPath(normalizedRight),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return string.Equals(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static string TrimQuotedPath(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "";
            }
            return value.Trim().Trim('"');
        }

        private static void SetAutoStart(bool enable, bool noTray)
        {
            lock (autoStartLock)
            {
                object service = null;
                object folder = null;
                object definition = null;
                object registrationInfo = null;
                object principal = null;
                object settings = null;
                object triggers = null;
                object trigger = null;
                object actions = null;
                object action = null;
                try
                {
                    Type serviceType = Type.GetTypeFromProgID("Schedule.Service");
                    if (serviceType == null)
                    {
                        throw new InvalidOperationException("当前系统不支持计划任务服务（Schedule.Service）。");
                    }

                    service = Activator.CreateInstance(serviceType);
                    ComCall(service, "Connect", Type.Missing, Type.Missing, Type.Missing, Type.Missing);
                    folder = ComCall(service, "GetFolder", "\\");

                    if (!enable)
                    {
                        try
                        {
                            ComCall(folder, "DeleteTask", AutoStartTaskName, 0);
                        }
                        catch (FileNotFoundException)
                        {
                            // 任务已经不存在，按关闭成功处理。
                        }
                        catch (COMException ex)
                        {
                            if (ex.ErrorCode != unchecked((int)0x80070002))
                            {
                                throw;
                            }
                        }

                        cachedAutoStart = new AutoStartInfo();
                        WriteAutoStartStateFile(false);
                        return;
                    }

                    if (string.IsNullOrEmpty(executablePath) || !File.Exists(executablePath))
                    {
                        throw new FileNotFoundException("未找到 FanDesk.exe，请先完成编译并确认程序路径。");
                    }

                    string currentUser;
                    using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                    {
                        currentUser = identity.Name;
                    }
                    definition = ComCall(service, "NewTask", 0);

                    registrationInfo = ComGet(definition, "RegistrationInfo");
                    ComSet(registrationInfo, "Description", "FanDesk 登录时静默启动（最高权限，免 UAC）");

                    principal = ComGet(definition, "Principal");
                    ComSet(principal, "UserId", currentUser);
                    ComSet(principal, "LogonType", 3);
                    ComSet(principal, "RunLevel", 1);

                    settings = ComGet(definition, "Settings");
                    ComSet(settings, "DisallowStartIfOnBatteries", false);
                    ComSet(settings, "StopIfGoingOnBatteries", false);
                    ComSet(settings, "StartWhenAvailable", true);
                    ComSet(settings, "ExecutionTimeLimit", "PT0S");
                    ComSet(settings, "MultipleInstances", 2);

                    triggers = ComGet(definition, "Triggers");
                    trigger = ComCall(triggers, "Create", 9);
                    ComSet(trigger, "UserId", currentUser);

                    actions = ComGet(definition, "Actions");
                    action = ComCall(actions, "Create", 0);
                    ComSet(action, "Path", executablePath);
                    ComSet(action, "Arguments", noTray ? "--silent --no-tray" : "--silent");
                    ComSet(action, "WorkingDirectory", appDir);

                    ComCall(folder, "RegisterTaskDefinition",
                        AutoStartTaskName, definition, 6, Type.Missing, Type.Missing, 3, Type.Missing);
                }
                finally
                {
                    ReleaseCom(action);
                    ReleaseCom(actions);
                    ReleaseCom(trigger);
                    ReleaseCom(triggers);
                    ReleaseCom(settings);
                    ReleaseCom(principal);
                    ReleaseCom(registrationInfo);
                    ReleaseCom(definition);
                    ReleaseCom(folder);
                    ReleaseCom(service);
                }

                RefreshAutoStartCache();
            }
        }

        private static object InvokeCom(object comObject, string memberName, BindingFlags bindingFlags, object[] args)
        {
            Type comType = comObject.GetType();
            try
            {
                return comType.InvokeMember(memberName, bindingFlags, null, comObject, args ?? new object[0]);
            }
            catch (TargetInvocationException ex)
            {
                // 晚绑定调用会把 COM 异常包在 TargetInvocationException 里，
                // 这里拆掉外层，便于上层按 FileNotFoundException / COMException 判断。
                if (ex.InnerException != null)
                {
                    throw ex.InnerException;
                }
                throw;
            }
        }

        private static object ComGet(object comObject, string memberName, params object[] indexArgs)
        {
            return InvokeCom(comObject, memberName, BindingFlags.GetProperty, indexArgs);
        }

        private static void ComSet(object comObject, string memberName, object value)
        {
            InvokeCom(comObject, memberName, BindingFlags.SetProperty, new object[] { value });
        }

        private static object ComCall(object comObject, string memberName, params object[] args)
        {
            return InvokeCom(comObject, memberName, BindingFlags.InvokeMethod, args);
        }

        private static void ReleaseCom(object comObject)
        {
            if (comObject == null)
            {
                return;
            }

            try
            {
                if (Marshal.IsComObject(comObject))
                {
                    Marshal.ReleaseComObject(comObject);
                }
            }
            catch (Exception)
            {
            }
        }

        private static void WritePortFile()
        {
            try
            {
                File.WriteAllText(portPath, BuildPortFileContent(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }

            try
            {
                Directory.CreateDirectory(userRuntimeDir);
                File.WriteAllText(userPortPath, BuildPortFileContent(), new UTF8Encoding(false));
                if (executablePath.Length > 0)
                {
                    File.WriteAllText(userInstallPathFile, executablePath, new UTF8Encoding(false));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }
        }

        private static void DeletePortFile()
        {
            // install.path 保留不删：退出服务后 AI Toolbox 插件仍可据此重新启动 FanDesk.exe。
            DeletePortFileAt(portPath);
            DeletePortFileAt(userPortPath);
        }

        private static void DeletePortFileAt(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    string content = File.ReadAllText(path, Encoding.UTF8).Trim();
                    if (string.Equals(content, BuildPortFileContent(), StringComparison.Ordinal))
                    {
                        File.Delete(path);
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        private static void ServerLoop()
        {
            while (!exiting)
            {
                HttpListenerContext context;
                try
                {
                    context = httpListener.GetContext();
                }
                catch (Exception)
                {
                    break;
                }

                ThreadPool.QueueUserWorkItem(HandleRequest, context);
            }
        }

        private static void HandleRequest(object state)
        {
            HttpListenerContext context = (HttpListenerContext)state;
            ApplySecurityHeaders(context.Response);
            try
            {
                string path = context.Request.Url.AbsolutePath;
                string method = context.Request.HttpMethod;

                string expectedHost = "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
                string hostHeader = context.Request.Headers["Host"];
                if (hostHeader == null || !string.Equals(hostHeader, expectedHost, StringComparison.OrdinalIgnoreCase))
                {
                    WriteJson(context, 403, CreateError("非法 Host 请求。"));
                    return;
                }

                if (string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
                {
                    WriteJson(context, 405, CreateError("不支持 OPTIONS 请求。"));
                    return;
                }

                string originHeader = context.Request.Headers["Origin"];
                if (!string.IsNullOrEmpty(originHeader))
                {
                    string expectedOrigin = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
                    if (!string.Equals(originHeader, expectedOrigin, StringComparison.OrdinalIgnoreCase))
                    {
                        WriteJson(context, 403, CreateError("非法 Origin 请求。"));
                        return;
                    }
                }

                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(path, "/", StringComparison.Ordinal) ||
                     string.Equals(path, "/index.html", StringComparison.OrdinalIgnoreCase)))
                {
                    ServeIndex(context);
                    return;
                }

                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(path, "/favicon.ico", StringComparison.OrdinalIgnoreCase))
                    {
                        ServeFile(context, Path.Combine(appDir, "FanDesk.ico"), "image/x-icon");
                        return;
                    }
                    if (string.Equals(path, "/icon.png", StringComparison.OrdinalIgnoreCase))
                    {
                        ServeFile(context, Path.Combine(appDir, "web", "icon.png"), "image/png");
                        return;
                    }
                    if (string.Equals(path, "/manifest.json", StringComparison.OrdinalIgnoreCase))
                    {
                        ServeManifest(context);
                        return;
                    }
                }

                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(path, "/api/status", StringComparison.OrdinalIgnoreCase))
                {
                    StatusPayload payload = BuildStatusPayload();
                    if (payload == null)
                    {
                        WriteJson(context, 503, CreateError("硬件监控正在初始化，请稍后重试。"));
                    }
                    else
                    {
                        WriteJson(context, 200, payload);
                    }
                    return;
                }

                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(path, "/api/remote", StringComparison.OrdinalIgnoreCase))
                {
                    HandleRemote(context);
                    return;
                }

                if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    HandlePost(context, path);
                    return;
                }

                WriteJson(context, 404, CreateError("接口不存在。"));
            }
            catch (Exception ex)
            {
                try
                {
                    WriteJson(context, 500, CreateError("服务器内部错误：" + ex.Message));
                }
                catch (Exception)
                {
                }
            }
        }

        private static void HandleRemote(HttpListenerContext context)
        {
            string remoteId = context.Request.QueryString["id"];
            RemoteHostConfig config = FindRemoteHostConfig(remoteId);
            if (config == null)
            {
                WriteJson(context, 404, CreateError("未配置的远端设备。"));
                return;
            }

            bool forceRefresh = string.Equals(context.Request.QueryString["refresh"], "1", StringComparison.Ordinal);
            object payload = GetRemoteStatus(config, forceRefresh);
            WriteJson(context, 200, payload);
        }

        private static object GetRemoteStatus(RemoteHostConfig config, bool forceRefresh)
        {
            RemoteCacheEntry cacheEntry = GetRemoteCacheEntry(config.id);
            lock (cacheEntry.SyncRoot)
            {
                long nowTicks = Environment.TickCount;
                if (!forceRefresh && cacheEntry.HasValue &&
                    (uint)(nowTicks - cacheEntry.CachedAtTicks) < (uint)RemoteCacheTtlMs)
                {
                    return cacheEntry.CachedPayload;
                }

                string errorMessage;
                RemoteStatusPayload status = CollectRemoteStatus(config, out errorMessage);
                if (status == null)
                {
                    return CreateRemoteErrorPayload(config, errorMessage);
                }

                cacheEntry.CachedPayload = status;
                cacheEntry.CachedAtTicks = Environment.TickCount;
                cacheEntry.HasValue = true;
                return status;
            }
        }

        private static RemoteCacheEntry GetRemoteCacheEntry(string id)
        {
            lock (remoteCacheTableLock)
            {
                RemoteCacheEntry entry;
                if (!remoteCacheEntries.TryGetValue(id, out entry))
                {
                    entry = new RemoteCacheEntry();
                    remoteCacheEntries.Add(id, entry);
                }
                return entry;
            }
        }

        private static RemoteStatusPayload CollectRemoteStatus(RemoteHostConfig config, out string errorMessage)
        {
            errorMessage = null;
            long startedTicks = Environment.TickCount;

            ProcessStartInfo startInfo = new ProcessStartInfo();
            startInfo.FileName = "ssh.exe";
            startInfo.Arguments = "-o BatchMode=yes -o ConnectTimeout=4 -o ServerAliveInterval=3 -o ServerAliveCountMax=1 -o StrictHostKeyChecking=accept-new -o LogLevel=ERROR " + config.user + "@" + config.host + " sh -s";
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = true;
            startInfo.RedirectStandardInput = true;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.StandardOutputEncoding = Encoding.UTF8;
            startInfo.StandardErrorEncoding = Encoding.UTF8;

            Process process;
            try
            {
                process = Process.Start(startInfo);
            }
            catch (Exception ex)
            {
                errorMessage = "无法启动 ssh.exe：" + ex.Message;
                return null;
            }

            if (process == null)
            {
                errorMessage = "无法启动 ssh.exe。";
                return null;
            }

            StringBuilder standardOutput = new StringBuilder();
            StringBuilder standardError = new StringBuilder();
            Thread outputThread = new Thread(delegate()
            {
                try
                {
                    standardOutput.Append(process.StandardOutput.ReadToEnd());
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex.ToString());
                }
            });
            outputThread.IsBackground = true;
            outputThread.Name = "FanDeskRemoteStdout";
            Thread errorThread = new Thread(delegate()
            {
                try
                {
                    standardError.Append(process.StandardError.ReadToEnd());
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex.ToString());
                }
            });
            errorThread.IsBackground = true;
            errorThread.Name = "FanDeskRemoteStderr";
            outputThread.Start();
            errorThread.Start();

            try
            {
                string script = RemoteProbeScript.Replace("\r\n", "\n").Replace("\r", "\n").TrimStart('\n');
                process.StandardInput.Write(script);
                process.StandardInput.Close();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }

            bool exited = false;
            try
            {
                exited = process.WaitForExit(RemoteSshTimeoutMs);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }

            if (!exited)
            {
                try
                {
                    process.Kill();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex.ToString());
                }
                try
                {
                    process.WaitForExit(1000);
                }
                catch (Exception)
                {
                }
                try
                {
                    process.Dispose();
                }
                catch (Exception)
                {
                }
                errorMessage = "SSH 连接超时（8s），设备可能离线或网络不可达。";
                return null;
            }

            outputThread.Join(2000);
            errorThread.Join(2000);

            string output = standardOutput.ToString();
            string errorOutput = standardError.ToString();
            int exitCode;
            try
            {
                exitCode = process.ExitCode;
            }
            catch (Exception)
            {
                exitCode = -1;
            }
            try
            {
                process.Dispose();
            }
            catch (Exception)
            {
            }

            if (exitCode != 0 || output.IndexOf("END=1", StringComparison.Ordinal) < 0)
            {
                string detail = errorOutput.Trim().Replace("\r", " ").Replace("\n", " ");
                if (detail.Length > 300)
                {
                    detail = detail.Substring(0, 300);
                }

                if (detail.Length == 0)
                {
                    detail = "ssh 退出码 " + exitCode.ToString(CultureInfo.InvariantCulture) + "，未返回完整探测数据。";
                }
                else
                {
                    detail = "ssh 退出码 " + exitCode.ToString(CultureInfo.InvariantCulture) + "：" + detail;
                }
                errorMessage = "SSH 采集失败（" + detail + "）";
                return null;
            }

            RemoteStatusPayload payload = ParseRemoteProbeOutput(config, output);
            payload.latencyMs = (int)(Environment.TickCount - startedTicks);
            if (payload.latencyMs < 0)
            {
                payload.latencyMs = 0;
            }
            return payload;
        }

        private static RemoteStatusPayload ParseRemoteProbeOutput(RemoteHostConfig config, string output)
        {
            RemoteStatusPayload payload = new RemoteStatusPayload();
            payload.ok = true;
            payload.id = config.id;
            payload.name = config.name;
            payload.host = config.host;
            payload.desc = config.desc;
            payload.timestamp = DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
            payload.system = new RemoteSystemInfo();
            payload.memory = new RemoteMemoryInfo();

            List<string[]> thermalRows = new List<string[]>();
            List<string[]> hwmonTempRows = new List<string[]>();
            List<string[]> fanRows = new List<string[]>();
            List<string[]> diskRows = new List<string[]>();
            List<string[]> volumeRows = new List<string[]>();
            long[] cpuStat1 = null;
            long[] cpuStat2 = null;
            string memValue = "";

            string[] lines = output.Split('\n');
            foreach (string rawLine in lines)
            {
                string line = rawLine.TrimEnd('\r');
                int separatorIndex = line.IndexOf('=');
                if (separatorIndex <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, separatorIndex);
                string value = line.Substring(separatorIndex + 1);

                if (string.Equals(key, "HOST", StringComparison.Ordinal))
                {
                    payload.system.hostname = value.Trim();
                }
                else if (string.Equals(key, "OS", StringComparison.Ordinal))
                {
                    payload.system.os = value.Trim();
                }
                else if (string.Equals(key, "MODEL", StringComparison.Ordinal))
                {
                    payload.system.cpuModel = value.Trim();
                }
                else if (string.Equals(key, "NPROC", StringComparison.Ordinal))
                {
                    int cores;
                    if (int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out cores) && cores > 0)
                    {
                        payload.system.cores = cores;
                    }
                }
                else if (string.Equals(key, "UPTIME", StringComparison.Ordinal))
                {
                    double uptime;
                    if (double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out uptime) && uptime >= 0)
                    {
                        payload.system.uptimeSec = Math.Round(uptime, 0, MidpointRounding.AwayFromZero);
                    }
                }
                else if (string.Equals(key, "LOAD", StringComparison.Ordinal))
                {
                    string[] loadParts = value.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (loadParts.Length >= 3)
                    {
                        double parsedLoad;
                        if (double.TryParse(loadParts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out parsedLoad))
                        {
                            payload.system.load1 = parsedLoad;
                        }
                        if (double.TryParse(loadParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out parsedLoad))
                        {
                            payload.system.load5 = parsedLoad;
                        }
                        if (double.TryParse(loadParts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out parsedLoad))
                        {
                            payload.system.load15 = parsedLoad;
                        }
                    }
                }
                else if (string.Equals(key, "CPU_STAT1", StringComparison.Ordinal))
                {
                    cpuStat1 = ParseRemoteCpuStat(value);
                }
                else if (string.Equals(key, "CPU_STAT2", StringComparison.Ordinal))
                {
                    cpuStat2 = ParseRemoteCpuStat(value);
                }
                else if (string.Equals(key, "MEM", StringComparison.Ordinal))
                {
                    memValue = value;
                }
                else if (string.Equals(key, "THERMAL", StringComparison.Ordinal))
                {
                    string[] parts = value.Split('|');
                    if (parts.Length >= 2)
                    {
                        thermalRows.Add(parts);
                    }
                }
                else if (string.Equals(key, "HWMON_TEMP", StringComparison.Ordinal))
                {
                    string[] parts = value.Split('|');
                    if (parts.Length >= 3)
                    {
                        hwmonTempRows.Add(parts);
                    }
                }
                else if (string.Equals(key, "FAN", StringComparison.Ordinal))
                {
                    string[] parts = value.Split('|');
                    if (parts.Length >= 3)
                    {
                        fanRows.Add(parts);
                    }
                }
                else if (string.Equals(key, "DISK", StringComparison.Ordinal))
                {
                    int firstSeparator = value.IndexOf('|');
                    int lastSeparator = value.LastIndexOf('|');
                    if (firstSeparator > 0 && lastSeparator > firstSeparator)
                    {
                        diskRows.Add(new string[]
                        {
                            value.Substring(0, firstSeparator),
                            value.Substring(firstSeparator + 1, lastSeparator - firstSeparator - 1),
                            value.Substring(lastSeparator + 1)
                        });
                    }
                }
                else if (string.Equals(key, "VOL", StringComparison.Ordinal))
                {
                    string[] parts = value.Split('|');
                    if (parts.Length >= 5)
                    {
                        volumeRows.Add(parts);
                    }
                }
            }

            payload.system.cpuPct = CalculateRemoteCpuPct(cpuStat1, cpuStat2, payload.system.load1, payload.system.cores);
            payload.memory = BuildRemoteMemory(memValue);
            payload.temps = BuildRemoteTemps(thermalRows, hwmonTempRows);
            payload.storages = BuildRemoteStorages(diskRows, volumeRows);
            payload.volumes = BuildRemoteVolumes(volumeRows);
            payload.fans = BuildRemoteFans(fanRows);
            payload.alerts = BuildRemoteAlerts(payload);
            return payload;
        }

        private static long[] ParseRemoteCpuStat(string value)
        {
            string[] parts = value.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                return null;
            }

            long[] values = new long[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                long parsed;
                if (!long.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                {
                    return null;
                }
                values[i] = parsed;
            }
            return values;
        }

        private static double? CalculateRemoteCpuPct(long[] first, long[] second, double load1, int cores)
        {
            if (first != null && second != null && first.Length >= 4 && second.Length >= 4)
            {
                int count = first.Length < second.Length ? first.Length : second.Length;
                long totalFirst = 0;
                long totalSecond = 0;
                for (int i = 0; i < count; i++)
                {
                    totalFirst += first[i];
                    totalSecond += second[i];
                }

                long totalDelta = totalSecond - totalFirst;
                if (totalDelta > 0)
                {
                    long idleFirst = first[3] + (first.Length > 4 ? first[4] : 0);
                    long idleSecond = second[3] + (second.Length > 4 ? second[4] : 0);
                    long idleDelta = idleSecond - idleFirst;
                    double busyPct = (1.0 - (idleDelta / (double)totalDelta)) * 100.0;
                    return Math.Round(Math.Max(0.0, Math.Min(100.0, busyPct)), 1, MidpointRounding.AwayFromZero);
                }
            }

            if (cores > 0)
            {
                double estimated = (load1 / cores) * 100.0;
                return Math.Round(Math.Max(0.0, Math.Min(100.0, estimated)), 1, MidpointRounding.AwayFromZero);
            }
            return null;
        }

        private static RemoteMemoryInfo BuildRemoteMemory(string memValue)
        {
            RemoteMemoryInfo memory = new RemoteMemoryInfo();
            string[] parts = memValue.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                return memory;
            }

            double totalKb;
            double availableKb;
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out totalKb) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out availableKb) ||
                totalKb <= 0)
            {
                return memory;
            }

            if (availableKb < 0)
            {
                availableKb = 0;
            }
            if (availableKb > totalKb)
            {
                availableKb = totalKb;
            }

            double usedKb = totalKb - availableKb;
            memory.totalGb = RoundRemoteGb(totalKb);
            memory.freeGb = RoundRemoteGb(availableKb);
            memory.usedGb = RoundRemoteGb(usedKb);
            memory.loadPct = Math.Round(usedKb / totalKb * 100.0, 1, MidpointRounding.AwayFromZero);
            return memory;
        }

        private static double RoundRemoteGb(double kb)
        {
            double gb = kb / 1048576.0;
            if (gb < 1.0)
            {
                return Math.Round(gb, 3, MidpointRounding.AwayFromZero);
            }
            return Math.Round(gb, 1, MidpointRounding.AwayFromZero);
        }

        private static List<RemoteTempInfo> BuildRemoteTemps(List<string[]> thermalRows, List<string[]> hwmonTempRows)
        {
            List<RemoteTempInfo> temps = new List<RemoteTempInfo>();

            double? packageTemp = null;
            string packageLabel = "CPU 封装";

            foreach (string[] row in hwmonTempRows)
            {
                double temp;
                if (!TryParseRemoteMilliTemp(row[2], out temp))
                {
                    continue;
                }
                string label = row.Length > 1 ? row[1] : "";
                if (label.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    packageTemp = temp;
                    break;
                }
            }

            if (!packageTemp.HasValue)
            {
                foreach (string[] row in thermalRows)
                {
                    double temp;
                    if (!TryParseRemoteMilliTemp(row[1], out temp))
                    {
                        continue;
                    }
                    if (row[0].IndexOf("x86_pkg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        row[0].IndexOf("cpu", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        packageTemp = temp;
                        packageLabel = "CPU 温度";
                        break;
                    }
                }
            }

            if (!packageTemp.HasValue)
            {
                foreach (string[] row in hwmonTempRows)
                {
                    double temp;
                    if (!TryParseRemoteMilliTemp(row[2], out temp))
                    {
                        continue;
                    }
                    if (row[0].IndexOf("cpu", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        packageTemp = temp;
                        packageLabel = "CPU 温度";
                        break;
                    }
                }
            }

            if (packageTemp.HasValue)
            {
                RemoteTempInfo packageInfo = new RemoteTempInfo();
                packageInfo.label = packageLabel;
                packageInfo.tempC = Math.Round(packageTemp.Value, 1, MidpointRounding.AwayFromZero);
                packageInfo.role = "cpu";
                temps.Add(packageInfo);
            }

            double? hottestCore = null;
            foreach (string[] row in hwmonTempRows)
            {
                double temp;
                if (!TryParseRemoteMilliTemp(row[2], out temp))
                {
                    continue;
                }
                string label = row.Length > 1 ? row[1] : "";
                if (IsRemoteCoreLabel(label) && (!hottestCore.HasValue || temp > hottestCore.Value))
                {
                    hottestCore = temp;
                }
            }
            if (hottestCore.HasValue)
            {
                RemoteTempInfo coreInfo = new RemoteTempInfo();
                coreInfo.label = "CPU 核心最高";
                coreInfo.tempC = Math.Round(hottestCore.Value, 1, MidpointRounding.AwayFromZero);
                coreInfo.role = "cpu";
                temps.Add(coreInfo);
            }

            double? gpuTemp = null;
            foreach (string[] row in thermalRows)
            {
                double temp;
                if (!TryParseRemoteMilliTemp(row[1], out temp))
                {
                    continue;
                }
                if (row[0].IndexOf("gpu", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    gpuTemp = temp;
                    break;
                }
            }
            if (!gpuTemp.HasValue)
            {
                foreach (string[] row in hwmonTempRows)
                {
                    double temp;
                    if (!TryParseRemoteMilliTemp(row[2], out temp))
                    {
                        continue;
                    }
                    if (row[0].IndexOf("gpu", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        gpuTemp = temp;
                        break;
                    }
                }
            }
            if (gpuTemp.HasValue)
            {
                RemoteTempInfo gpuInfo = new RemoteTempInfo();
                gpuInfo.label = "GPU SoC";
                gpuInfo.tempC = Math.Round(gpuTemp.Value, 1, MidpointRounding.AwayFromZero);
                gpuInfo.role = "gpu";
                temps.Add(gpuInfo);
            }

            double? boardTemp = null;
            foreach (string[] row in hwmonTempRows)
            {
                double temp;
                if (!TryParseRemoteMilliTemp(row[2], out temp))
                {
                    continue;
                }
                if (IsRemoteBoardChip(row[0]) && (!boardTemp.HasValue || temp < boardTemp.Value))
                {
                    boardTemp = temp;
                }
            }
            if (boardTemp.HasValue)
            {
                RemoteTempInfo boardInfo = new RemoteTempInfo();
                boardInfo.label = "主板";
                boardInfo.tempC = Math.Round(boardTemp.Value, 1, MidpointRounding.AwayFromZero);
                boardInfo.role = "board";
                temps.Add(boardInfo);
            }

            if (temps.Count == 0)
            {
                foreach (string[] row in thermalRows)
                {
                    double temp;
                    if (!TryParseRemoteMilliTemp(row[1], out temp))
                    {
                        continue;
                    }
                    RemoteTempInfo fallbackInfo = new RemoteTempInfo();
                    fallbackInfo.label = string.IsNullOrEmpty(row[0]) ? "温度探头" : row[0];
                    fallbackInfo.tempC = Math.Round(temp, 1, MidpointRounding.AwayFromZero);
                    fallbackInfo.role = "board";
                    temps.Add(fallbackInfo);
                    break;
                }
            }

            return temps;
        }

        private static bool TryParseRemoteMilliTemp(string rawValue, out double tempC)
        {
            tempC = 0;
            double raw;
            string text = rawValue == null ? "" : rawValue.Trim();
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out raw))
            {
                return false;
            }

            if (raw >= 1000.0 || raw <= -1000.0)
            {
                raw = raw / 1000.0;
            }
            if (raw <= -40.0 || raw >= 150.0)
            {
                return false;
            }

            tempC = raw;
            return true;
        }

        private static bool IsRemoteCoreLabel(string label)
        {
            if (string.IsNullOrEmpty(label))
            {
                return false;
            }
            return label.StartsWith("Core", StringComparison.OrdinalIgnoreCase) ||
                   label.StartsWith("CPU Core", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsRemoteBoardChip(string chip)
        {
            if (string.IsNullOrEmpty(chip))
            {
                return false;
            }

            string lower = chip.ToLowerInvariant();
            return lower.StartsWith("it87") ||
                   lower.StartsWith("nct") ||
                   lower.StartsWith("w83") ||
                   lower.StartsWith("f71") ||
                   lower.StartsWith("fintek") ||
                   lower.IndexOf("superio") >= 0;
        }

        private static List<RemoteStorageInfo> BuildRemoteStorages(List<string[]> diskRows, List<string[]> volumeRows)
        {
            List<RemoteStorageInfo> storages = new List<RemoteStorageInfo>();
            Dictionary<string, RemoteStorageInfo> storageByDevice = new Dictionary<string, RemoteStorageInfo>(StringComparer.OrdinalIgnoreCase);

            foreach (string[] row in diskRows)
            {
                if (row.Length < 3)
                {
                    continue;
                }

                string device = GetBaseBlockDevice(row[0]);
                string model = row[1].Trim();
                int temperature;
                bool hasTemperature =
                    int.TryParse(row[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out temperature) &&
                    temperature > 0 && temperature < 120;

                RemoteStorageInfo storage = new RemoteStorageInfo();
                storage.device = device;
                storage.name = model.Length > 0 ? model : (device.Length > 0 ? device : "未知存储设备");
                if (hasTemperature)
                {
                    storage.tempC = temperature;
                }
                storages.Add(storage);
                if (device.Length > 0)
                {
                    storageByDevice[device] = storage;
                }
            }

            Dictionary<string, double> totalKbByDevice = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, double> freeKbByDevice = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, bool> seenFilesystems = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (string[] row in volumeRows)
            {
                if (row.Length < 5)
                {
                    continue;
                }

                string filesystem = row[1].Trim();
                string normalizedFilesystem = StripSubvolumeSuffix(filesystem);
                if (normalizedFilesystem.Length == 0 || seenFilesystems.ContainsKey(normalizedFilesystem))
                {
                    continue;
                }

                double totalKb;
                double availableKb;
                if (!double.TryParse(row[2], NumberStyles.Float, CultureInfo.InvariantCulture, out totalKb) ||
                    !double.TryParse(row[4], NumberStyles.Float, CultureInfo.InvariantCulture, out availableKb))
                {
                    continue;
                }
                if (totalKb <= 0 || availableKb < 0)
                {
                    continue;
                }

                string device = GetBaseBlockDevice(filesystem);
                if (device.Length == 0 || !storageByDevice.ContainsKey(device))
                {
                    continue;
                }

                seenFilesystems[normalizedFilesystem] = true;
                double existingTotal;
                double existingFree;
                totalKbByDevice.TryGetValue(device, out existingTotal);
                freeKbByDevice.TryGetValue(device, out existingFree);
                totalKbByDevice[device] = existingTotal + totalKb;
                freeKbByDevice[device] = existingFree + availableKb;
            }

            List<RemoteStorageInfo> result = new List<RemoteStorageInfo>();
            foreach (RemoteStorageInfo storage in storages)
            {
                double totalKb;
                if (storage.device.Length > 0 && totalKbByDevice.TryGetValue(storage.device, out totalKb) && totalKb > 0)
                {
                    double freeKb;
                    freeKbByDevice.TryGetValue(storage.device, out freeKb);
                    if (freeKb < 0)
                    {
                        freeKb = 0;
                    }
                    if (freeKb > totalKb)
                    {
                        freeKb = totalKb;
                    }

                    storage.totalGb = RoundRemoteGb(totalKb);
                    storage.freeGb = RoundRemoteGb(freeKb);
                    storage.usedPct = Math.Round(Math.Max(0.0, Math.Min(100.0, (1.0 - freeKb / totalKb) * 100.0)), 1, MidpointRounding.AwayFromZero);
                }

                if (storage.tempC.HasValue || storage.totalGb.HasValue)
                {
                    result.Add(storage);
                }
            }

            return result;
        }

        private static string GetBaseBlockDevice(string filesystem)
        {
            if (string.IsNullOrEmpty(filesystem))
            {
                return "";
            }

            string path = StripSubvolumeSuffix(filesystem.Trim());
            int slash = path.LastIndexOf('/');
            string name = slash >= 0 ? path.Substring(slash + 1) : path;
            if (name.Length == 0)
            {
                return "";
            }

            if (name.StartsWith("nvme", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("mmcblk", StringComparison.OrdinalIgnoreCase))
            {
                int partitionIndex = name.LastIndexOf('p');
                if (partitionIndex > 0 && partitionIndex < name.Length - 1 && IsAllDigits(name, partitionIndex + 1))
                {
                    return name.Substring(0, partitionIndex);
                }
                return name;
            }

            int end = name.Length;
            while (end > 0 && char.IsDigit(name[end - 1]))
            {
                end--;
            }
            return end > 0 ? name.Substring(0, end) : name;
        }

        private static string StripSubvolumeSuffix(string filesystem)
        {
            if (string.IsNullOrEmpty(filesystem))
            {
                return "";
            }

            int bracket = filesystem.IndexOf('[');
            return bracket > 0 ? filesystem.Substring(0, bracket) : filesystem;
        }

        private static bool IsAllDigits(string value, int startIndex)
        {
            for (int i = startIndex; i < value.Length; i++)
            {
                if (!char.IsDigit(value[i]))
                {
                    return false;
                }
            }
            return true;
        }

        private static List<RemoteVolumeInfo> BuildRemoteVolumes(List<string[]> volumeRows)
        {
            List<RemoteVolumeInfo> volumes = new List<RemoteVolumeInfo>();
            foreach (string[] row in volumeRows)
            {
                if (row.Length < 5)
                {
                    continue;
                }

                double totalKb;
                double usedKb;
                double availableKb;
                if (!double.TryParse(row[2], NumberStyles.Float, CultureInfo.InvariantCulture, out totalKb) ||
                    !double.TryParse(row[3], NumberStyles.Float, CultureInfo.InvariantCulture, out usedKb) ||
                    !double.TryParse(row[4], NumberStyles.Float, CultureInfo.InvariantCulture, out availableKb))
                {
                    continue;
                }
                if (totalKb <= 0 || usedKb < 0 || availableKb < 0)
                {
                    continue;
                }

                RemoteVolumeInfo volume = new RemoteVolumeInfo();
                volume.mount = row[0];
                volume.label = row[1];
                volume.device = GetBaseBlockDevice(row[1]);
                volume.totalGb = RoundRemoteGb(totalKb);
                volume.usedGb = RoundRemoteGb(usedKb);
                volume.freeGb = RoundRemoteGb(availableKb);
                double capacity = usedKb + availableKb;
                double usedPct = capacity > 0 ? usedKb / capacity * 100.0 : 0.0;
                volume.usedPct = Math.Round(Math.Max(0.0, Math.Min(100.0, usedPct)), 1, MidpointRounding.AwayFromZero);
                volumes.Add(volume);
            }
            return volumes;
        }

        private static List<RemoteFanInfo> BuildRemoteFans(List<string[]> fanRows)
        {
            List<RemoteFanInfo> fans = new List<RemoteFanInfo>();
            foreach (string[] row in fanRows)
            {
                if (row.Length < 3)
                {
                    continue;
                }

                int rpm;
                if (!int.TryParse(row[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out rpm))
                {
                    continue;
                }
                if (rpm < 0)
                {
                    rpm = 0;
                }

                string fileName = row[1];
                if (fileName.EndsWith("_input", StringComparison.OrdinalIgnoreCase))
                {
                    fileName = fileName.Substring(0, fileName.Length - 6);
                }

                RemoteFanInfo fan = new RemoteFanInfo();
                fan.label = (row[0] + " " + fileName).Trim();
                fan.rpm = rpm;
                fans.Add(fan);
            }
            return fans;
        }

        private static List<AlertInfo> BuildRemoteAlerts(RemoteStatusPayload payload)
        {
            List<AlertInfo> alerts = new List<AlertInfo>();

            RemoteTempInfo hottestTemp = null;
            foreach (RemoteTempInfo temp in payload.temps)
            {
                bool isCpuOrGpu = string.Equals(temp.role, "cpu", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(temp.role, "gpu", StringComparison.OrdinalIgnoreCase);
                if (!isCpuOrGpu)
                {
                    continue;
                }
                if (hottestTemp == null || temp.tempC > hottestTemp.tempC)
                {
                    hottestTemp = temp;
                }
            }

            if (hottestTemp != null && hottestTemp.tempC >= 80.0)
            {
                alerts.Add(CreateAlert("danger", "远端温度过高",
                    string.Format(CultureInfo.InvariantCulture,
                        "{0} 当前 {1:0.0}°C，请立即检查远端设备散热与环境温度。", hottestTemp.label, hottestTemp.tempC)));
            }
            else if (hottestTemp != null && hottestTemp.tempC >= 68.0)
            {
                alerts.Add(CreateAlert("warn", "远端温度偏高",
                    string.Format(CultureInfo.InvariantCulture,
                        "{0} 当前 {1:0.0}°C，建议关注散热状态。", hottestTemp.label, hottestTemp.tempC)));
            }

            List<string> hotStorages = new List<string>();
            foreach (RemoteStorageInfo storage in payload.storages)
            {
                if (storage.tempC.HasValue && storage.tempC.Value >= 60.0)
                {
                    hotStorages.Add(string.Format(CultureInfo.InvariantCulture, "{0} {1:0.0}°C", storage.name, storage.tempC.Value));
                }
            }
            if (hotStorages.Count > 0)
            {
                alerts.Add(CreateAlert("warn", "远端硬盘温度偏高",
                    string.Join("；", hotStorages.ToArray()) + "，建议加强散热。"));
            }

            foreach (RemoteVolumeInfo volume in payload.volumes)
            {
                double freePct = 100.0 - volume.usedPct;
                if (volume.usedPct > 92.0)
                {
                    alerts.Add(CreateAlert("danger", "远端磁盘空间严重不足",
                        string.Format(CultureInfo.InvariantCulture,
                            "{0} 剩余空间不足：仅剩 {1:0.0} GB（{2:0.0}%）。", volume.mount, volume.freeGb, freePct)));
                }
                else if (volume.usedPct > 85.0)
                {
                    alerts.Add(CreateAlert("warn", "远端磁盘空间不足",
                        string.Format(CultureInfo.InvariantCulture,
                            "{0} 剩余空间不足：仅剩 {1:0.0} GB（{2:0.0}%）。", volume.mount, volume.freeGb, freePct)));
                }
            }

            if (payload.memory != null && payload.memory.loadPct.HasValue && payload.memory.loadPct.Value >= 90.0)
            {
                double totalGb = payload.memory.totalGb.HasValue ? payload.memory.totalGb.Value : 0.0;
                alerts.Add(CreateAlert("warn", "远端内存占用偏高",
                    string.Format(CultureInfo.InvariantCulture,
                        "内存已使用 {0:0.0}%，共 {1:0.0} GB。", payload.memory.loadPct.Value, totalGb)));
            }

            if (alerts.Count == 0)
            {
                alerts.Add(CreateAlert("ok", "远端设备运行正常", "温度、内存与磁盘空间均在安全范围。"));
            }

            return alerts;
        }

        private static Dictionary<string, object> CreateRemoteErrorPayload(RemoteHostConfig config, string errorMessage)
        {
            Dictionary<string, object> payload = new Dictionary<string, object>();
            payload["ok"] = false;
            payload["id"] = config.id;
            payload["name"] = config.name;
            payload["host"] = config.host;
            payload["desc"] = config.desc;
            payload["error"] = string.IsNullOrEmpty(errorMessage) ? "SSH 采集失败。" : errorMessage;
            return payload;
        }

private const string RemoteProbeScript = @"
LC_ALL=C
export LC_ALL

echo ""HOST=$(uname -n 2>/dev/null)""
os_name=""""
if [ -r /etc/os-release ]; then
  . /etc/os-release 2>/dev/null
  os_name=$PRETTY_NAME
  [ -z ""$os_name"" ] && os_name=$NAME
fi
if [ -z ""$os_name"" ] && [ -r /etc/openwrt_release ]; then
  . /etc/openwrt_release 2>/dev/null
  os_name=$DISTRIB_DESCRIPTION
fi
[ -z ""$os_name"" ] && os_name=$(uname -sr 2>/dev/null)
echo ""OS=$os_name""
if [ -r /proc/device-tree/model ]; then
  echo ""MODEL=$(tr -d '\000' < /proc/device-tree/model 2>/dev/null)""
else
  echo ""MODEL=$(grep -m1 'model name' /proc/cpuinfo 2>/dev/null | sed 's/^[^:]*:[[:space:]]*//')""
fi
nproc=$(grep -c '^processor' /proc/cpuinfo 2>/dev/null)
[ -n ""$nproc"" ] && [ ""$nproc"" -gt 0 ] 2>/dev/null || nproc=1
echo ""NPROC=$nproc""
read uptime_sec rest < /proc/uptime
echo ""UPTIME=$uptime_sec""
read load1 load5 load15 rest < /proc/loadavg
echo ""LOAD=$load1 $load5 $load15""
echo ""CPU_STAT1=$(grep '^cpu ' /proc/stat | cut -d' ' -f2-)""
sleep 0.4 2>/dev/null || sleep 1
echo ""CPU_STAT2=$(grep '^cpu ' /proc/stat | cut -d' ' -f2-)""

mem_total=$(awk '/^MemTotal:/{print $2}' /proc/meminfo 2>/dev/null)
mem_avail=$(awk '/^MemAvailable:/{print $2}' /proc/meminfo 2>/dev/null)
if [ -z ""$mem_avail"" ]; then
  mem_free=$(awk '/^MemFree:/{print $2}' /proc/meminfo 2>/dev/null)
  mem_buffers=$(awk '/^Buffers:/{print $2}' /proc/meminfo 2>/dev/null)
  mem_cached=$(awk '/^Cached:/{print $2}' /proc/meminfo 2>/dev/null)
  [ -z ""$mem_free"" ] && mem_free=0
  [ -z ""$mem_buffers"" ] && mem_buffers=0
  [ -z ""$mem_cached"" ] && mem_cached=0
  mem_avail=$((mem_free + mem_buffers + mem_cached))
fi
echo ""MEM=$mem_total $mem_avail""

for z in /sys/class/thermal/thermal_zone*; do
  [ -r ""$z/temp"" ] || continue
  echo ""THERMAL=$(cat ""$z/type"" 2>/dev/null)|$(cat ""$z/temp"" 2>/dev/null)""
done

for h in /sys/class/hwmon/hwmon*; do
  [ -d ""$h"" ] || continue
  chip=$(cat ""$h/name"" 2>/dev/null)
  for t in ""$h""/temp*_input; do
    [ -r ""$t"" ] || continue
    f=${t##*/}
    f=${f%_input}
    label=$(cat ""$h/${f}_label"" 2>/dev/null)
    echo ""HWMON_TEMP=$chip|$label|$(cat ""$t"" 2>/dev/null)""
  done
done

for h in /sys/class/hwmon/hwmon*; do
  [ -d ""$h"" ] || continue
  chip=$(cat ""$h/name"" 2>/dev/null)
  for t in ""$h""/fan*_input; do
    [ -r ""$t"" ] || continue
    echo ""FAN=$chip|${t##*/}|$(cat ""$t"" 2>/dev/null)""
  done
done

if command -v smartctl >/dev/null 2>&1; then
  for d in /dev/sd[a-z] /dev/nvme[0-9]n[0-9]; do
    [ -b ""$d"" ] || continue
    model=""""
    if command -v lsblk >/dev/null 2>&1; then
      model=$(lsblk -ndo MODEL ""$d"" 2>/dev/null | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')
    fi
    [ -z ""$model"" ] && model=$(smartctl -i ""$d"" 2>/dev/null | sed -n 's/^Device Model:[[:space:]]*//p' | head -n1)
    [ -z ""$model"" ] && model=$(smartctl -i ""$d"" 2>/dev/null | sed -n 's/^Model Number:[[:space:]]*//p' | head -n1)
    [ -z ""$model"" ] && model=${d##*/}
    temp=""""
    attrs=$(smartctl -A ""$d"" 2>/dev/null)
    temp=$(printf '%s\n' ""$attrs"" | grep 'Temperature_Celsius' | head -n1 | awk '{print $10}')
    if [ -z ""$temp"" ]; then
      temp=$(printf '%s\n' ""$attrs"" | grep 'Airflow_Temperature' | head -n1 | awk '{print $10}')
    fi
    if [ -z ""$temp"" ]; then
      temp=$(printf '%s\n' ""$attrs"" | grep 'Temperature:' | head -n1 | sed 's/.*Temperature:[[:space:]]*//' | awk '{print $1}')
    fi
    [ -z ""$temp"" ] && temp=0
    echo ""DISK=${d##*/}|$model|$temp""
  done
fi

df -Pk 2>/dev/null | while read fs total used avail cap mount; do
  [ ""$fs"" = ""Filesystem"" ] && continue
  [ -z ""$mount"" ] && continue
  case ""$fs"" in
    tmpfs|devtmpfs|udev|squashfs|none|overlay|//*) continue ;;
  esac
  case ""$mount"" in
    /dev|/dev/*|/run|/run/*|/sys|/sys/*|/proc|/proc/*|/boot/efi|/rom|/rom/*|/overlay|/overlay/*) continue ;;
  esac
  case ""$total"" in
    ''|*[!0-9]*) continue ;;
  esac
  [ ""$total"" -lt 65536 ] && continue
  echo ""VOL=$mount|$fs|$total|$used|$avail""
done
echo ""END=1""
";

        private static void ApplySecurityHeaders(HttpListenerResponse response)
        {
            response.Headers["X-Frame-Options"] = "DENY";
            response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'";
            response.Headers["X-Content-Type-Options"] = "nosniff";
        }

        private static bool SecureTokenEquals(string expected, string actual)
        {
            if (expected == null)
            {
                expected = "";
            }
            if (actual == null)
            {
                actual = "";
            }

            int difference = expected.Length ^ actual.Length;
            int maxLength = expected.Length > actual.Length ? expected.Length : actual.Length;
            for (int i = 0; i < maxLength; i++)
            {
                char expectedChar = i < expected.Length ? expected[i] : '\0';
                char actualChar = i < actual.Length ? actual[i] : '\0';
                difference |= expectedChar ^ actualChar;
            }

            return difference == 0;
        }

        private static bool HasJsonContentType(HttpListenerRequest request)
        {
            string contentType = request.ContentType;
            if (string.IsNullOrEmpty(contentType))
            {
                return false;
            }

            return contentType.TrimStart().StartsWith("application/json", StringComparison.OrdinalIgnoreCase);
        }

        private static void HandlePost(HttpListenerContext context, string path)
        {
            string providedToken = context.Request.Headers["X-FanDesk-Token"];
            if (!SecureTokenEquals(apiToken, providedToken))
            {
                WriteJson(context, 403, CreateError("Token 校验失败。"));
                return;
            }

            bool requiresJsonBody = string.Equals(path, "/api/mode", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(path, "/api/fan", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(path, "/api/theme", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(path, "/api/autostart", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(path, "/api/preset/save", StringComparison.OrdinalIgnoreCase);
            if (requiresJsonBody && !HasJsonContentType(context.Request))
            {
                WriteJson(context, 415, CreateError("请求 Content-Type 必须为 application/json。"));
                return;
            }

            if (string.Equals(path, "/api/mode", StringComparison.OrdinalIgnoreCase))
            {
                HandleMode(context);
                return;
            }
            if (string.Equals(path, "/api/fan", StringComparison.OrdinalIgnoreCase))
            {
                HandleFan(context);
                return;
            }
            if (string.Equals(path, "/api/preset/save", StringComparison.OrdinalIgnoreCase))
            {
                bool saved;
                lock (stateLock)
                {
                    saved = SaveCustomPresetLocked();
                    if (saved)
                    {
                        RefreshLocked(false);
                    }
                }

                if (!saved)
                {
                    WriteJson(context, 400, CreateError("当前所有风扇均处于自动默认模式，请先手动调整至少一路风扇后再保存。"));
                    return;
                }

                WriteJson(context, 200, BuildStatusPayload());
                return;
            }
            if (string.Equals(path, "/api/theme", StringComparison.OrdinalIgnoreCase))
            {
                HandleTheme(context);
                return;
            }
            if (string.Equals(path, "/api/autostart", StringComparison.OrdinalIgnoreCase))
            {
                HandleAutoStart(context);
                return;
            }
            if (string.Equals(path, "/api/show", StringComparison.OrdinalIgnoreCase))
            {
                OpenPanel();
                WriteJson(context, 200, CreateOk());
                return;
            }
            if (string.Equals(path, "/api/exit", StringComparison.OrdinalIgnoreCase))
            {
                WriteJson(context, 200, CreateOk());
                Thread exitThread = new Thread(delegate()
                {
                    Thread.Sleep(120);
                    ExitApplication();
                });
                exitThread.IsBackground = true;
                exitThread.Start();
                return;
            }

            WriteJson(context, 404, CreateError("接口不存在。"));
        }

        private static void HandleMode(HttpListenerContext context)
        {
            Dictionary<string, object> data = ReadJsonBody(context);
            if (data == null)
            {
                WriteJson(context, 400, CreateError("请求内容不是有效的 JSON。"));
                return;
            }

            string mode = GetString(data, "mode");
            if (string.IsNullOrEmpty(mode) || !IsKnownMode(mode))
            {
                WriteJson(context, 400, CreateError("mode 参数无效。"));
                return;
            }

            if (string.Equals(mode, "custom", StringComparison.OrdinalIgnoreCase) && !customPresetSaved)
            {
                WriteJson(context, 400, CreateError("尚未保存自定义预设，请先调整风扇并保存。"));
                return;
            }

            string error = null;
            lock (stateLock)
            {
                try
                {
                    ApplyPresetLocked(mode);
                    RefreshLocked(false);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
            }

            if (error != null)
            {
                WriteJson(context, 500, CreateError("切换模式失败：" + error));
                return;
            }

            WriteJson(context, 200, BuildStatusPayload());
        }

        private static void HandleFan(HttpListenerContext context)
        {
            Dictionary<string, object> data = ReadJsonBody(context);
            if (data == null)
            {
                WriteJson(context, 400, CreateError("请求内容不是有效的 JSON。"));
                return;
            }

            string controlId = GetString(data, "controlId");
            string action = GetString(data, "action");
            int percent;
            bool hasPercent = TryGetInt(data, "percent", out percent);

            if (string.IsNullOrEmpty(controlId))
            {
                WriteJson(context, 400, CreateError("缺少 controlId 参数。"));
                return;
            }
            if (string.IsNullOrEmpty(action))
            {
                WriteJson(context, 400, CreateError("缺少 action 参数。"));
                return;
            }

            string error = null;
            lock (stateLock)
            {
                FanBinding binding;
                if (!fanBindingsById.TryGetValue(controlId, out binding))
                {
                    error = "未找到指定风扇：" + controlId;
                }
                else
                {
                    error = ApplyFanOperationLocked(binding, action, percent, hasPercent);
                    if (error == null)
                    {
                        RefreshLocked(false);
                    }
                }
            }

            if (error != null)
            {
                WriteJson(context, 400, CreateError(error));
                return;
            }

            WriteJson(context, 200, BuildStatusPayload());
        }

        private static void HandleTheme(HttpListenerContext context)
        {
            Dictionary<string, object> data = ReadJsonBody(context);
            if (data == null)
            {
                WriteJson(context, 400, CreateError("请求内容不是有效的 JSON。"));
                return;
            }

            string requestedTheme = GetString(data, "theme");
            if (!string.Equals(requestedTheme, "light", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(requestedTheme, "dark", StringComparison.OrdinalIgnoreCase))
            {
                WriteJson(context, 400, CreateError("theme 参数必须为 light 或 dark。"));
                return;
            }

            string normalized = requestedTheme.ToLowerInvariant();
            lock (stateLock)
            {
                theme = normalized;
                SaveConfig();
            }

            Dictionary<string, object> result = new Dictionary<string, object>();
            result["ok"] = true;
            result["theme"] = normalized;
            WriteJson(context, 200, result);
        }

        private static void HandleAutoStart(HttpListenerContext context)
        {
            Dictionary<string, object> data = ReadJsonBody(context);
            if (data == null)
            {
                WriteJson(context, 400, CreateError("请求内容不是有效的 JSON。"));
                return;
            }

            object enabledValue;
            if (!data.TryGetValue("enabled", out enabledValue) || !(enabledValue is bool))
            {
                WriteJson(context, 400, CreateError("缺少布尔字段 enabled"));
                return;
            }

            bool enabled = (bool)enabledValue;
            bool noTray = false;
            object noTrayValue;
            if (data.TryGetValue("noTray", out noTrayValue) && noTrayValue is bool)
            {
                noTray = (bool)noTrayValue;
            }

            try
            {
                SetAutoStart(enabled, noTray);
            }
            catch (Exception ex)
            {
                WriteJson(context, 500, CreateError("切换开机自启失败：" + ex.Message));
                return;
            }

            StatusPayload payload = BuildStatusPayload();
            if (payload == null)
            {
                WriteJson(context, 503, CreateError("硬件监控正在初始化，请稍后重试。"));
                return;
            }

            WriteJson(context, 200, payload);
        }

        private static Dictionary<string, object> ReadJsonBody(HttpListenerContext context)
        {
            try
            {
                long contentLength = context.Request.ContentLength64;
                if (contentLength < 0 || contentLength > 65536)
                {
                    return null;
                }

                Encoding encoding = context.Request.ContentEncoding;
                if (encoding == null)
                {
                    encoding = Encoding.UTF8;
                }

                byte[] buffer = new byte[8192];
                int totalRead = 0;
                using (MemoryStream memoryStream = new MemoryStream())
                {
                    while (true)
                    {
                        int read = context.Request.InputStream.Read(buffer, 0, buffer.Length);
                        if (read <= 0)
                        {
                            break;
                        }

                        totalRead += read;
                        if (totalRead > 65536)
                        {
                            return null;
                        }
                        memoryStream.Write(buffer, 0, read);
                    }

                    string body = encoding.GetString(memoryStream.ToArray());
                    if (string.IsNullOrWhiteSpace(body))
                    {
                        return null;
                    }

                    JavaScriptSerializer serializer = new JavaScriptSerializer();
                    object parsed = serializer.DeserializeObject(body);
                    return parsed as Dictionary<string, object>;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string GetString(Dictionary<string, object> data, string key)
        {
            object value;
            if (data == null || !data.TryGetValue(key, out value) || value == null)
            {
                return null;
            }

            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static bool TryGetInt(Dictionary<string, object> data, string key, out int value)
        {
            value = 0;
            object raw;
            if (data == null || !data.TryGetValue(key, out raw) || raw == null)
            {
                return false;
            }

            try
            {
                value = Convert.ToInt32(raw, CultureInfo.InvariantCulture);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static Dictionary<string, object> CreateError(string message)
        {
            Dictionary<string, object> payload = new Dictionary<string, object>();
            payload["ok"] = false;
            payload["error"] = message;
            return payload;
        }

        private static Dictionary<string, object> CreateOk()
        {
            Dictionary<string, object> payload = new Dictionary<string, object>();
            payload["ok"] = true;
            return payload;
        }

        private static void WriteJson(HttpListenerContext context, int statusCode, object payload)
        {
            try
            {
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                string json = serializer.Serialize(payload);
                byte[] bytes = Encoding.UTF8.GetBytes(json);

                context.Response.StatusCode = statusCode;
                context.Response.ContentType = "application/json; charset=utf-8";
                context.Response.Headers["Cache-Control"] = "no-store";
                context.Response.ContentLength64 = bytes.Length;
                context.Response.OutputStream.Write(bytes, 0, bytes.Length);
                context.Response.Close();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
                try
                {
                    context.Response.Abort();
                }
                catch (Exception)
                {
                }
            }
        }

        private static void ServeIndex(HttpListenerContext context)
        {
            string indexPath = Path.Combine(appDir, "web", "index.html");
            byte[] body;
            string contentType = "text/html; charset=utf-8";

            try
            {
                if (File.Exists(indexPath))
                {
                    string html = File.ReadAllText(indexPath, Encoding.UTF8);
                    html = html.Replace("__FANDESK_TOKEN__", apiToken);
                    body = Encoding.UTF8.GetBytes(html);
                }
                else
                {
                    string fallback =
                        "<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">" +
                        "<title>FanDesk</title><style>body{font-family:'Segoe UI',system-ui,sans-serif;" +
                        "background:#0b1220;color:#e2e8f0;display:flex;min-height:100vh;align-items:center;" +
                        "justify-content:center;margin:0}.card{max-width:560px;padding:32px 36px;border-radius:20px;" +
                        "background:#111c30;border:1px solid #1e3a5f;box-shadow:0 18px 50px rgba(0,0,0,.45)}" +
                        "h1{margin:0 0 12px;font-size:26px}p{line-height:1.8;color:#94a3b8}</style></head>" +
                        "<body><div class=\"card\"><h1>FanDesk 面板尚未就绪</h1>" +
                        "<p>后端服务已正常运行，但没有找到 <code>web\\index.html</code>。</p>" +
                        "<p>请将前端页面放到该路径后刷新此页面。</p></div></body></html>";
                    body = Encoding.UTF8.GetBytes(fallback);
                }

                context.Response.StatusCode = 200;
                context.Response.ContentType = contentType;
                context.Response.Headers["Cache-Control"] = "no-store";
                context.Response.ContentLength64 = body.Length;
                context.Response.OutputStream.Write(body, 0, body.Length);
                context.Response.Close();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
                try
                {
                    WriteJson(context, 500, CreateError("读取 web/index.html 失败：" + ex.Message));
                }
                catch (Exception)
                {
                }
            }
        }

        private static void ServeFile(HttpListenerContext context, string filePath, string contentType)
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    WriteJson(context, 404, CreateError("文件不存在。"));
                    return;
                }

                byte[] body = File.ReadAllBytes(filePath);
                context.Response.StatusCode = 200;
                context.Response.ContentType = contentType;
                context.Response.Headers["Cache-Control"] = "no-cache";
                context.Response.ContentLength64 = body.Length;
                context.Response.OutputStream.Write(body, 0, body.Length);
                context.Response.Close();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
                try
                {
                    context.Response.Abort();
                }
                catch (Exception)
                {
                }
            }
        }

        private static void ServeManifest(HttpListenerContext context)
        {
            string manifest =
                "{\"name\":\"FanDesk\",\"short_name\":\"FanDesk\",\"start_url\":\"/\"," +
                "\"display\":\"standalone\",\"background_color\":\"#F4F5F7\"," +
                "\"theme_color\":\"#F4F5F7\",\"icons\":[{\"src\":\"/icon.png\"," +
                "\"sizes\":\"256x256\",\"type\":\"image/png\"}]}";

            try
            {
                byte[] body = Encoding.UTF8.GetBytes(manifest);
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/manifest+json; charset=utf-8";
                context.Response.Headers["Cache-Control"] = "no-cache";
                context.Response.ContentLength64 = body.Length;
                context.Response.OutputStream.Write(body, 0, body.Length);
                context.Response.Close();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
                try
                {
                    context.Response.Abort();
                }
                catch (Exception)
                {
                }
            }
        }

        private static void InitializeTray()
        {
            trayIconImage = CreateTrayIcon();
            trayMenu = new ContextMenuStrip();

            ToolStripMenuItem openItem = new ToolStripMenuItem("打开面板");
            openItem.Click += delegate { OpenPanel(); };
            trayMenu.Items.Add(openItem);
            trayMenu.Items.Add(new ToolStripSeparator());

            menuDefault = new ToolStripMenuItem("BIOS 默认");
            menuDefault.Click += delegate { ApplyPresetFromTray("default"); };
            trayMenu.Items.Add(menuDefault);

            menuSilent = new ToolStripMenuItem(GetPresetLabel("silent"));
            menuSilent.Click += delegate { ApplyPresetFromTray("silent"); };
            trayMenu.Items.Add(menuSilent);

            menuBalanced = new ToolStripMenuItem(GetPresetLabel("balanced"));
            menuBalanced.Click += delegate { ApplyPresetFromTray("balanced"); };
            trayMenu.Items.Add(menuBalanced);

            menuCooling = new ToolStripMenuItem(GetPresetLabel("cooling"));
            menuCooling.Click += delegate { ApplyPresetFromTray("cooling"); };
            trayMenu.Items.Add(menuCooling);

            menuCustom = new ToolStripMenuItem(GetModeLabel("custom"));
            menuCustom.Click += delegate { ApplyPresetFromTray("custom"); };
            trayMenu.Items.Add(menuCustom);

            trayMenu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem exitItem = new ToolStripMenuItem("恢复默认并退出");
            exitItem.Click += delegate { ExitApplication(); };
            trayMenu.Items.Add(exitItem);

            trayMenu.Opening += delegate { UpdateTrayChecks(); };

            trayIcon = new NotifyIcon();
            trayIcon.Icon = trayIconImage;
            trayIcon.Text = "FanDesk 风扇与温度监控";
            trayIcon.ContextMenuStrip = trayMenu;
            trayIcon.Visible = true;
            trayIcon.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                {
                    OpenPanelThrottled();
                }
            };
        }

        private static Icon CreateTrayIcon()
        {
            try
            {
                string iconPath = Path.Combine(appDir, "FanDesk.ico");
                if (File.Exists(iconPath))
                {
                    return new Icon(iconPath, 32, 32);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }

            using (Bitmap bitmap = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.Clear(Color.Transparent);
                    DrawFanLogo(graphics, 32f);
                }

                IntPtr handle = bitmap.GetHicon();
                try
                {
                    using (Icon temporary = Icon.FromHandle(handle))
                    {
                        return (Icon)temporary.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(handle);
                }
            }
        }

        private static void DrawFanLogo(Graphics graphics, float size)
        {
            float centerX = size / 2f;
            float centerY = size / 2f;
            float radius = size * 0.48f;

            graphics.TranslateTransform(centerX, centerY);

            using (GraphicsPath backgroundPath = new GraphicsPath())
            {
                backgroundPath.AddEllipse(-radius, -radius, radius * 2f, radius * 2f);
                using (PathGradientBrush backgroundBrush = new PathGradientBrush(backgroundPath))
                {
                    backgroundBrush.CenterColor = Color.FromArgb(255, 30, 48, 78);
                    backgroundBrush.SurroundColors = new Color[] { Color.FromArgb(255, 7, 12, 22) };
                    graphics.FillPath(backgroundBrush, backgroundPath);
                }
            }

            using (Pen ringPen = new Pen(Color.FromArgb(180, 86, 196, 240), Math.Max(1f, size * 0.045f)))
            {
                graphics.DrawEllipse(ringPen, -radius * 0.92f, -radius * 0.92f, radius * 1.84f, radius * 1.84f);
            }

            for (int bladeIndex = 0; bladeIndex < 4; bladeIndex++)
            {
                using (GraphicsPath bladePath = CreateBladePath(size))
                {
                    using (LinearGradientBrush bladeBrush = new LinearGradientBrush(
                        new PointF(-size * 0.30f, -size * 0.46f),
                        new PointF(size * 0.34f, size * 0.20f),
                        Color.FromArgb(255, 125, 211, 252),
                        Color.FromArgb(255, 37, 99, 235)))
                    {
                        graphics.FillPath(bladeBrush, bladePath);
                    }
                }
                graphics.RotateTransform(90f);
            }

            float hubRadius = size * 0.105f;
            using (LinearGradientBrush hubBrush = new LinearGradientBrush(
                new PointF(-hubRadius, -hubRadius),
                new PointF(hubRadius, hubRadius),
                Color.FromArgb(255, 241, 245, 249),
                Color.FromArgb(255, 100, 116, 139)))
            {
                graphics.FillEllipse(hubBrush, -hubRadius, -hubRadius, hubRadius * 2f, hubRadius * 2f);
            }
            using (Pen hubPen = new Pen(Color.FromArgb(190, 15, 23, 42), Math.Max(1f, size * 0.014f)))
            {
                graphics.DrawEllipse(hubPen, -hubRadius, -hubRadius, hubRadius * 2f, hubRadius * 2f);
            }
        }

        private static GraphicsPath CreateBladePath(float size)
        {
            float unit = size / 100f;
            GraphicsPath path = new GraphicsPath();
            path.StartFigure();
            path.AddBezier(0f, -12f * unit,
                14f * unit, -16f * unit,
                27f * unit, -29f * unit,
                8f * unit, -44f * unit);
            path.AddBezier(8f * unit, -44f * unit,
                0f, -48f * unit,
                -13f * unit, -39f * unit,
                -8f * unit, -22f * unit);
            path.AddBezier(-8f * unit, -22f * unit,
                -6f * unit, -17f * unit,
                -3f * unit, -13f * unit,
                0f, -12f * unit);
            path.CloseFigure();
            return path;
        }

        private const uint WM_SETICON = 0x0080;
        private const int ICON_SMALL = 0;
        private const int ICON_BIG = 1;
        private const uint IMAGE_ICON = 1;
        private const uint LR_LOADFROMFILE = 0x0010;
        private const uint SMTO_ABORTIFHUNG = 0x0002;

        private static readonly Guid AppUserModelFormatId =
            new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        private static readonly Guid PropertyStoreInterfaceId =
            new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct PropertyKey
        {
            public Guid FormatId;
            public int PropertyId;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct PropVariant
        {
            [FieldOffset(0)]
            public ushort VariantType;
            [FieldOffset(8)]
            public IntPtr PointerValue;
            [FieldOffset(16)]
            public ulong ReservedPadding;
        }

        [ComImport]
        [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig]
            int GetCount(out uint propertyCount);

            [PreserveSig]
            int GetAt(uint propertyIndex, out PropertyKey key);

            [PreserveSig]
            int GetValue(ref PropertyKey key, out PropVariant value);

            [PreserveSig]
            int SetValue(ref PropertyKey key, ref PropVariant value);

            [PreserveSig]
            int Commit();
        }

        [DllImport("shell32.dll")]
        private static extern int SHGetPropertyStoreForWindow(
            IntPtr hWnd, ref Guid interfaceId, out IPropertyStore propertyStore);

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant propVariant);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadImage(
            IntPtr instance, string name, uint imageType, int width, int height, uint loadFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        private static void UpdateTrayChecksSafe()
        {
            try
            {
                if (trayMenu == null)
                {
                    return;
                }
                if (trayMenu.InvokeRequired)
                {
                    trayMenu.BeginInvoke(new MethodInvoker(UpdateTrayChecks));
                    return;
                }
                UpdateTrayChecks();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }
        }

        private static void UpdateTrayChecks()
        {
            if (trayMenu == null)
            {
                return;
            }

            string mode = activeMode;
            if (menuDefault != null)
            {
                menuDefault.Checked = string.Equals(mode, "default", StringComparison.OrdinalIgnoreCase);
            }
            if (menuSilent != null)
            {
                menuSilent.Checked = string.Equals(mode, "silent", StringComparison.OrdinalIgnoreCase);
            }
            if (menuBalanced != null)
            {
                menuBalanced.Checked = string.Equals(mode, "balanced", StringComparison.OrdinalIgnoreCase);
            }
            if (menuCooling != null)
            {
                menuCooling.Checked = string.Equals(mode, "cooling", StringComparison.OrdinalIgnoreCase);
            }
            if (menuCustom != null)
            {
                menuCustom.Text = GetModeLabel("custom");
                menuCustom.Enabled = customPresetSaved;
                menuCustom.Checked = string.Equals(mode, "custom", StringComparison.OrdinalIgnoreCase);
            }
        }

        private static void ApplyPresetFromTray(string mode)
        {
            string error = null;
            lock (stateLock)
            {
                try
                {
                    ApplyPresetLocked(mode);
                    RefreshLocked(false);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
            }

            if (error == null)
            {
                ShowBalloon("FanDesk", "已切换到" + GetModeLabel(mode) + "。", ToolTipIcon.Info);
            }
            else
            {
                ShowBalloon("FanDesk 操作失败", error, ToolTipIcon.Warning);
            }
        }

        private static string GetPresetLabel(string mode)
        {
            PresetConfig preset;
            if (presetConfigs.TryGetValue(mode, out preset) && !string.IsNullOrEmpty(preset.label))
            {
                return preset.label;
            }
            if (string.Equals(mode, "silent", StringComparison.OrdinalIgnoreCase))
            {
                return "静音模式";
            }
            if (string.Equals(mode, "balanced", StringComparison.OrdinalIgnoreCase))
            {
                return "均衡模式";
            }
            if (string.Equals(mode, "cooling", StringComparison.OrdinalIgnoreCase))
            {
                return "强冷散热";
            }
            return mode;
        }

        private static string GetModeLabel(string mode)
        {
            if (string.Equals(mode, "default", StringComparison.OrdinalIgnoreCase))
            {
                return "BIOS 默认";
            }
            if (string.Equals(mode, "manual", StringComparison.OrdinalIgnoreCase))
            {
                return "手动调节";
            }
            if (string.Equals(mode, "custom", StringComparison.OrdinalIgnoreCase))
            {
                return "我的预设";
            }
            return GetPresetLabel(mode);
        }

        private static void ShowBalloon(string title, string text, ToolTipIcon icon)
        {
            try
            {
                if (trayIcon != null)
                {
                    trayIcon.ShowBalloonTip(2500, title, text, icon);
                }
            }
            catch (Exception)
            {
            }
        }

        private static void OpenPanelThrottled()
        {
            long now = DateTime.UtcNow.Ticks;
            if (now - lastPanelOpenTicks < TimeSpan.FromMilliseconds(800).Ticks)
            {
                return;
            }
            lastPanelOpenTicks = now;
            OpenPanel();
        }

        private static void OpenPanel()
        {
            if (port <= 0)
            {
                return;
            }

            string url = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/";
            string edgePath = FindEdgePath();

            if (edgePath == null)
            {
                if (!OpenUnelevated(url, "", appDir))
                {
                    try
                    {
                        ProcessStartInfo browserInfo = new ProcessStartInfo(url);
                        browserInfo.UseShellExecute = true;
                        Process.Start(browserInfo);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine(ex.ToString());
                    }
                }
                return;
            }

            string profileDirectory = Path.Combine(appDir, "edge-profile");
            string arguments = string.Format(CultureInfo.InvariantCulture,
                "--app=\"{0}\" --user-data-dir=\"{1}\" --window-size=1020,760",
                url, profileDirectory);

            if (OpenUnelevated(edgePath, arguments, appDir))
            {
                StartWindowIconWorker();
                return;
            }

            try
            {
                ProcessStartInfo edgeInfo = new ProcessStartInfo(edgePath, arguments);
                edgeInfo.WorkingDirectory = appDir;
                edgeInfo.UseShellExecute = false;
                Process.Start(edgeInfo);
                StartWindowIconWorker();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }
        }

        private static void StartWindowIconWorker()
        {
            Thread worker = new Thread(ApplyWindowIconWorker);
            worker.IsBackground = true;
            worker.Name = "FanDeskWindowIcon";
            worker.Start();
        }

        private static void ApplyWindowIconWorker()
        {
            try
            {
                IntPtr targetWindow = IntPtr.Zero;
                DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                while (!exiting && DateTime.UtcNow < deadline)
                {
                    targetWindow = FindFanDeskEdgeWindow();
                    if (targetWindow != IntPtr.Zero)
                    {
                        break;
                    }
                    Thread.Sleep(250);
                }

                if (targetWindow == IntPtr.Zero || exiting)
                {
                    return;
                }

                ApplyWindowIdentity(targetWindow);
                EnsureWindowIconHandles();
                SendWindowIcons(targetWindow);

                Thread.Sleep(800);
                if (!exiting)
                {
                    SendWindowIcons(targetWindow);
                }

                Thread.Sleep(1700);
                if (!exiting)
                {
                    SendWindowIcons(targetWindow);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }
        }

        private static IntPtr FindFanDeskEdgeWindow()
        {
            IntPtr foundWindow = IntPtr.Zero;

            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (foundWindow != IntPtr.Zero)
                {
                    return false;
                }
                if (!IsWindowVisible(hWnd))
                {
                    return true;
                }

                int titleLength = GetWindowTextLength(hWnd);
                if (titleLength <= 0)
                {
                    return true;
                }

                StringBuilder titleBuilder = new StringBuilder(titleLength + 1);
                GetWindowText(hWnd, titleBuilder, titleBuilder.Capacity);
                string title = titleBuilder.ToString();
                if (!string.Equals(title, "FanDesk", StringComparison.OrdinalIgnoreCase) &&
                    !title.StartsWith("FanDesk —", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                uint processId;
                GetWindowThreadProcessId(hWnd, out processId);
                if (processId == 0)
                {
                    return true;
                }

                try
                {
                    using (Process ownerProcess = Process.GetProcessById((int)processId))
                    {
                        if (string.Equals(ownerProcess.ProcessName, "msedge", StringComparison.OrdinalIgnoreCase))
                        {
                            foundWindow = hWnd;
                            return false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex.ToString());
                }

                return true;
            }, IntPtr.Zero);

            return foundWindow;
        }

        private static void ApplyWindowIdentity(IntPtr hWnd)
        {
            IPropertyStore propertyStore = null;
            try
            {
                Guid interfaceId = PropertyStoreInterfaceId;
                int result = SHGetPropertyStoreForWindow(hWnd, ref interfaceId, out propertyStore);
                if (result != 0 || propertyStore == null)
                {
                    return;
                }

                SetStringProperty(propertyStore, 5, "FanDesk.ControlPanel.App");
                SetStringProperty(propertyStore, 3, Path.Combine(appDir, "FanDesk.ico"));
                SetStringProperty(propertyStore, 4, "FanDesk");
                SetStringProperty(propertyStore, 2, "\"" + Path.Combine(appDir, "FanDesk.exe") + "\"");
                propertyStore.Commit();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
            }
            finally
            {
                if (propertyStore != null && Marshal.IsComObject(propertyStore))
                {
                    try
                    {
                        Marshal.ReleaseComObject(propertyStore);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        private static void SetStringProperty(IPropertyStore propertyStore, int propertyId, string value)
        {
            PropertyKey key = new PropertyKey();
            key.FormatId = AppUserModelFormatId;
            key.PropertyId = propertyId;

            PropVariant variant = new PropVariant();
            variant.VariantType = 31;
            variant.ReservedPadding = 0;
            variant.PointerValue = Marshal.StringToCoTaskMemUni(value);
            try
            {
                int result = propertyStore.SetValue(ref key, ref variant);
                if (result != 0)
                {
                    Debug.WriteLine("IPropertyStore.SetValue failed: 0x" +
                        result.ToString("X8", CultureInfo.InvariantCulture));
                }
            }
            finally
            {
                PropVariantClear(ref variant);
            }
        }

        private static void EnsureWindowIconHandles()
        {
            lock (windowIconLock)
            {
                string iconPath = Path.Combine(appDir, "FanDesk.ico");
                if (!File.Exists(iconPath))
                {
                    return;
                }
                if (windowBigIconHandle == IntPtr.Zero)
                {
                    windowBigIconHandle = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, 48, 48, LR_LOADFROMFILE);
                }
                if (windowSmallIconHandle == IntPtr.Zero)
                {
                    windowSmallIconHandle = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);
                }
            }
        }

        private static void SendWindowIcons(IntPtr hWnd)
        {
            IntPtr bigHandle;
            IntPtr smallHandle;
            lock (windowIconLock)
            {
                bigHandle = windowBigIconHandle;
                smallHandle = windowSmallIconHandle;
            }

            IntPtr result;
            if (bigHandle != IntPtr.Zero)
            {
                SendMessageTimeout(hWnd, WM_SETICON, (IntPtr)ICON_BIG, bigHandle,
                    SMTO_ABORTIFHUNG, 1000, out result);
            }
            if (smallHandle != IntPtr.Zero)
            {
                SendMessageTimeout(hWnd, WM_SETICON, (IntPtr)ICON_SMALL, smallHandle,
                    SMTO_ABORTIFHUNG, 1000, out result);
            }
        }

        private static void DestroyWindowIconHandles()
        {
            lock (windowIconLock)
            {
                if (windowBigIconHandle != IntPtr.Zero)
                {
                    DestroyIcon(windowBigIconHandle);
                    windowBigIconHandle = IntPtr.Zero;
                }
                if (windowSmallIconHandle != IntPtr.Zero)
                {
                    DestroyIcon(windowSmallIconHandle);
                    windowSmallIconHandle = IntPtr.Zero;
                }
            }
        }

        private static string FindEdgePath()
        {
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

            if (string.IsNullOrEmpty(programFilesX86))
            {
                programFilesX86 = @"C:\Program Files (x86)";
            }
            if (string.IsNullOrEmpty(programFiles))
            {
                programFiles = @"C:\Program Files";
            }

            string[] candidates = new string[]
            {
                Path.Combine(programFilesX86, @"Microsoft\Edge\Application\msedge.exe"),
                Path.Combine(programFiles, @"Microsoft\Edge\Application\msedge.exe")
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i]))
                {
                    return candidates[i];
                }
            }

            return null;
        }

        private static bool OpenUnelevated(string fileName, string arguments, string workingDirectory)
        {
            object shellApplication = null;
            try
            {
                Type shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null)
                {
                    return false;
                }

                shellApplication = Activator.CreateInstance(shellType);
                object[] invokeArguments = new object[] { fileName, arguments, workingDirectory, "open", 1 };
                shellType.InvokeMember("ShellExecute", BindingFlags.InvokeMethod, null, shellApplication, invokeArguments);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
                return false;
            }
            finally
            {
                if (shellApplication != null && Marshal.IsComObject(shellApplication))
                {
                    try
                    {
                        Marshal.ReleaseComObject(shellApplication);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        private static void ExitApplication()
        {
            if (Interlocked.Exchange(ref exitStarted, 1) != 0)
            {
                return;
            }

            // 顺序固定：先启动看门狗，再执行 Cleanup，最后隐藏托盘并退出；看门狗兜底 8 秒后强制结束进程。
            Thread watchdog = new Thread(delegate()
            {
                Thread.Sleep(8000);
                Environment.Exit(0);
            });
            watchdog.IsBackground = true;
            watchdog.Name = "FanDeskExitWatchdog";
            watchdog.Start();

            Cleanup();

            try
            {
                if (trayIcon != null)
                {
                    trayIcon.Visible = false;
                }
            }
            catch (Exception)
            {
            }

            try
            {
                Application.Exit();
            }
            catch (Exception)
            {
            }
        }

        private static void Cleanup()
        {
            if (Interlocked.Exchange(ref cleanupStarted, 1) != 0)
            {
                return;
            }

            exiting = true;
            stopEvent.Set();

            try
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            }
            catch (Exception)
            {
            }

            try
            {
                if (httpListener != null)
                {
                    httpListener.Stop();
                    httpListener.Close();
                    httpListener = null;
                }
            }
            catch (Exception)
            {
            }

            lock (stateLock)
            {
                if (computer != null)
                {
                    foreach (FanBinding binding in fanBindings)
                    {
                        try
                        {
                            binding.Control.SetDefault();
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine(ex.ToString());
                        }
                    }

                    try
                    {
                        computer.Close();
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine(ex.ToString());
                    }
                    computer = null;
                }
            }

            DeletePortFile();

            try
            {
                if (trayIcon != null)
                {
                    trayIcon.Visible = false;
                    trayIcon.Dispose();
                    trayIcon = null;
                }
            }
            catch (Exception)
            {
            }

            try
            {
                if (trayIconImage != null)
                {
                    trayIconImage.Dispose();
                    trayIconImage = null;
                }
            }
            catch (Exception)
            {
            }

            DestroyWindowIconHandles();
        }

        private sealed class VolatileSettings : ISettings
        {
            private readonly Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly object sync = new object();

            public bool Contains(string name)
            {
                lock (sync)
                {
                    return values.ContainsKey(name);
                }
            }

            public void SetValue(string name, string value)
            {
                lock (sync)
                {
                    values[name] = value;
                }
            }

            public string GetValue(string name, string value)
            {
                lock (sync)
                {
                    string stored;
                    if (values.TryGetValue(name, out stored))
                    {
                        return stored;
                    }
                }
                return value;
            }

            public void Remove(string name)
            {
                lock (sync)
                {
                    values.Remove(name);
                }
            }
        }

        private sealed class UpdateVisitor : IVisitor
        {
            public void VisitComputer(IComputer target)
            {
                target.Traverse(this);
            }

            public void VisitHardware(IHardware hardware)
            {
                try
                {
                    hardware.Update();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex.ToString());
                }

                foreach (IHardware subHardware in hardware.SubHardware)
                {
                    subHardware.Accept(this);
                }
            }

            public void VisitSensor(ISensor sensor)
            {
            }

            public void VisitParameter(IParameter parameter)
            {
            }
        }

        private sealed class FanProfile
        {
            public string Label;
            public string Role;
            public bool CanStop;
            public int MinPercent;
            public int MaxPercent;
            public int? NoiseThreshold;
            public string Hint;
            public bool Known;

            public FanProfile(string label, string role, bool canStop, int minPercent, int maxPercent,
                              int? noiseThreshold, string hint, bool known)
            {
                Label = label;
                Role = role;
                CanStop = canStop;
                MinPercent = minPercent;
                MaxPercent = maxPercent;
                NoiseThreshold = noiseThreshold;
                Hint = hint;
                Known = known;
            }
        }

        private sealed class FanBinding
        {
            public ISensor ControlSensor;
            public IControl Control;
            public ISensor FanSensor;
            public string ControlId;
            public string FanId;
            public FanProfile Profile;
            public int OriginalOrder;
        }

        private sealed class Snapshot
        {
            public string builtAt;
            public HardwareInfo hardware;
            public List<FanInfo> fans;
            public List<AlertInfo> alerts;
        }

        private sealed class StatusPayload
        {
            public string appName = AppName;
            public string version = AppVersion;
            public bool ok = true;
            public string timestamp;
            public bool isAdmin;
            public bool pawnIoInstalled;
            public string activeMode;
            public string theme;
            public string localHostName = "本机";
            public string executablePath = "";
            public bool failSafeTriggered;
            public string failSafeReason;
            public List<AlertInfo> alerts;
            public HardwareInfo hardware;
            public List<FanInfo> fans;
            public Dictionary<string, object> presets;
            public List<RemoteHostConfig> remoteHosts = new List<RemoteHostConfig>();
            public AutoStartInfo autoStart = new AutoStartInfo();
        }

        private sealed class AutoStartInfo
        {
            public bool enabled;
            public bool noTray;
        }

        private sealed class AlertInfo
        {
            public string level;
            public string title;
            public string detail;
        }

        private sealed class HardwareInfo
        {
            public CpuInfo cpu = new CpuInfo();
            public GpuInfo gpu = new GpuInfo();
            public MotherboardInfo motherboard = new MotherboardInfo();
            public MemoryInfo memory = new MemoryInfo();
            public List<StorageInfo> storages = new List<StorageInfo>();
            public List<VolumeInfo> volumes = new List<VolumeInfo>();
        }

        private sealed class CpuInfo
        {
            public string name = "";
            public double? tempTctl;
            public double? tempCcd;
            public double? powerW;
            public double? loadPct;
        }

        private sealed class GpuInfo
        {
            public string name = "";
            public double? tempCore;
            public double? tempHotSpot;
            public double? powerW;
            public double? loadPct;
            public double? memoryLoadPct;
            public double? memoryUsedGb;
            public double? memoryTotalGb;
        }

        private sealed class MotherboardInfo
        {
            public string name = "";
            public double? tempSystem;
            public double? tempVrm;
            public double? tempSocket;
        }

        private sealed class MemoryInfo
        {
            public double? usedGb;
            public double? totalGb;
            public double? loadPct;
        }

        private sealed class StorageInfo
        {
            public string name = "";
            public double? tempC;
            public double? freeGb;
            public double? totalGb;
            public double? usedPct;
        }

        private sealed class VolumeInfo
        {
            public string mount = "";
            public string label = "";
            public double totalGb;
            public double freeGb;
            public double usedGb;
            public double usedPct;
        }

        private sealed class RemoteHostConfig
        {
            public string id = "";
            public string name = "";
            public string host = "";
            public string user = "";
            public string desc = "";
        }

        private sealed class FanProfileConfig
        {
            public string label = "";
            public string role = "case";
            public bool canStop;
            public int minPercent;
            public int maxPercent = 100;
            public int? noiseThreshold;
            public string hint = "";
            public int order = -1;
            public bool known;
        }

        private sealed class PresetConfig
        {
            public string label = "";
            public string desc = "";
            public Dictionary<string, int> targets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class RemoteCacheEntry
        {
            public readonly object SyncRoot = new object();
            public RemoteStatusPayload CachedPayload;
            public long CachedAtTicks;
            public bool HasValue;
        }

        private sealed class RemoteStatusPayload
        {
            public bool ok = true;
            public string id = "";
            public string name = "";
            public string host = "";
            public string desc = "";
            public string timestamp = "";
            public int latencyMs;
            public RemoteSystemInfo system = new RemoteSystemInfo();
            public List<RemoteTempInfo> temps = new List<RemoteTempInfo>();
            public RemoteMemoryInfo memory = new RemoteMemoryInfo();
            public List<RemoteStorageInfo> storages = new List<RemoteStorageInfo>();
            public List<RemoteVolumeInfo> volumes = new List<RemoteVolumeInfo>();
            public List<RemoteFanInfo> fans = new List<RemoteFanInfo>();
            public List<AlertInfo> alerts = new List<AlertInfo>();
        }

        private sealed class RemoteSystemInfo
        {
            public string hostname = "";
            public string os = "";
            public string cpuModel = "";
            public int cores;
            public double uptimeSec;
            public double load1;
            public double load5;
            public double load15;
            public double? cpuPct;
        }

        private sealed class RemoteTempInfo
        {
            public string label = "";
            public double tempC;
            public string role = "board";
        }

        private sealed class RemoteMemoryInfo
        {
            public double? usedGb;
            public double? totalGb;
            public double? freeGb;
            public double? loadPct;
        }

        private sealed class RemoteStorageInfo
        {
            public string name = "";
            public string device = "";
            public double? tempC;
            public double? freeGb;
            public double? totalGb;
            public double? usedPct;
        }

        private sealed class RemoteVolumeInfo
        {
            public string mount = "";
            public string label = "";
            public string device = "";
            public double totalGb;
            public double usedGb;
            public double freeGb;
            public double usedPct;
        }

        private sealed class RemoteFanInfo
        {
            public string label = "";
            public int rpm;
        }

        private sealed class FanInfo
        {
            public string controlId;
            public string fanId;
            public string rawName;
            public string label;
            public string role;
            public bool connected;
            public int rpm;
            public int percent;
            public string controlMode;
            public bool canStop;
            public int minPercent;
            public int maxPercent;
            public int? noiseThreshold;
            public string hint;
        }
    }
}
