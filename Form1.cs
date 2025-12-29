using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Scale_OBA
{
    public partial class Form1 : Form
    {
        private const string ApiBaseUrl = "http://192.168.28.37:8800/api/cartons/weight";

        // 箱號格式：SE + 2位數 + 1英文字母 + 5位數，例如 SE25C12005
        private static readonly Regex CartonSnRegex = new Regex(@"^SE\d{2}[A-Z]\d{5}$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // 從秤重字串抓數字
        private static readonly Regex WeightNumberRegex = new Regex(@"-?\d+(\.\d+)?",
            RegexOptions.Compiled);

        // 20g = 0.02kg
        private const double WeightToleranceKg = 0.02;

        // 秤重機 SerialPort：9600 8N1
        private const int ScaleBaudRate = 9600;
        private const Parity ScaleParity = Parity.None;
        private const int ScaleDataBits = 8;
        private const StopBits ScaleStopBits = StopBits.One;

        // 若秤重機一行結尾不是 CRLF，請改成 "\r"
        private const string ScaleNewLine = "\r\n";

        // 若秤重機送資料頻率很高，可做節流（毫秒）
        private const int WeightUiUpdateMinIntervalMs = 150;

        private static readonly HttpClient _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8)
        };

        private SerialPort _scalePort;
        private readonly object _rxLock = new object();
        private readonly StringBuilder _rxBuffer = new StringBuilder();
        private DateTime _lastWeightUiUpdate = DateTime.MinValue;

        // Timer1：顯示時間 + 重連檢查
        private int _reconnectTickCounter = 0;

        // 目前選定 COM
        private string _selectedComPort = "COM1";
        private bool _suppressComPortEvent = false;

        // 用 token 防止清除/新掃碼後，舊的 await 回來又回寫 UI
        private int _processToken = 0;

        public Form1()
        {
            InitializeComponent();

            WireUpEvents();
            InitUiState();

            InitComPortsCombo();   // 先選定 COM
            InitTimer1();
            InitScaleSerial();     // 用選定 COM 連線
        }

        private void WireUpEvents()
        {
            if (txtBoxSN != null)
                txtBoxSN.KeyDown += txtBoxSN_KeyDown;

            // 不在程式碼中綁 Leave；若 Designer 有綁，txtBoxSN_Leave 也會直接 return
            if (comboBoxComPorts != null)
                comboBoxComPorts.SelectedIndexChanged += comboBoxComPorts_SelectedIndexChanged;

            if (btnChkCom != null)
                btnChkCom.Click += btnChkCom_Click;

            if (btnClear != null)
                btnClear.Click += btnClear_Click;

            if (chkRealTime != null)
                chkRealTime.CheckedChanged += chkRealTime_CheckedChanged;

            this.FormClosing += Form1_FormClosing;
        }

        private void InitUiState()
        {
            if (lblCheckResult != null)
            {
                lblCheckResult.Text = string.Empty;
                lblCheckResult.ForeColor = Color.Gainsboro;
            }

            if (lblRealTime != null)
            {
                lblRealTime.Enabled = true;
                lblRealTime.ForeColor = Color.Black;
                lblRealTime.Text = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            }            
        }

        // =========================
        // 即時比對 CheckBox
        // =========================
        private void chkRealTime_CheckedChanged(object sender, EventArgs e)
        {
            // 勾選/取消時立刻更新一次顯示（若資料齊全會顯示相符/不符）
            UpdateRealtimeCompareIfNeeded();
        }

        private bool IsRealtimeMode()
        {
            return chkRealTime != null && chkRealTime.Checked;
        }

        private void UpdateRealtimeCompareIfNeeded()
        {
            try
            {
                if (!IsRealtimeMode())
                    return;

                if (txtWeightNow == null || txtWeightRecord == null)
                    return;

                if (!TryParseWeight(txtWeightNow.Text, out double nowW))
                    return;

                if (!TryParseWeight(txtWeightRecord.Text, out double recW))
                    return;

                bool matched = Math.Abs(nowW - recW) <= WeightToleranceKg;
                SetResult(matched ? "重量相符" : "重量不符", isOk: matched);
            }
            catch
            {
            }
        }

        // =========================
        // Fix：即使 Designer 綁定 Leave，也直接忽略，避免點按鈕觸發 API
        // =========================
        private void txtBoxSN_Leave(object sender, EventArgs e)
        {
            return;
        }

        // =========================
        // btnClear：清除箱號/記錄/結果
        // 需求：不必清除 chkRealTime 狀態（Enabled/Checked 都不動）
        // =========================
        private void btnClear_Click(object sender, EventArgs e)
        {
            try
            {
                Interlocked.Increment(ref _processToken); // invalidate pending requests

                if (txtBoxSN != null) txtBoxSN.Text = string.Empty;
                if (txtWeightRecord != null) txtWeightRecord.Text = string.Empty;

                if (lblCheckResult != null)
                {
                    lblCheckResult.Text = string.Empty;
                    lblCheckResult.ForeColor = Color.Gainsboro;
                }

                FocusSnBox(selectAll: false);
            }
            catch
            {
            }
        }

        // =========================
        // btnChkCom：重新掃描 COM（保留原選擇，必要時才回退 COM1）
        // =========================
        private void btnChkCom_Click(object sender, EventArgs e)
        {
            try
            {
                InitComPortsCombo();
                LogDebug("btnChkCom: rescan COM done, selected=" + _selectedComPort);
            }
            catch (Exception ex)
            {
                LogDebug("btnChkCom_Click error: " + ex.Message);
            }
        }

        // =========================
        // COM Ports ComboBox
        // =========================
        private void InitComPortsCombo()
        {
            if (comboBoxComPorts == null) return;

            try
            {
                string prevSelected = _selectedComPort;

                var ports = SerialPort.GetPortNames()
                                      .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                                      .ToList();

                if (!ports.Any(p => string.Equals(p, "COM1", StringComparison.OrdinalIgnoreCase)))
                    ports.Insert(0, "COM1");

                ports = ports.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                _suppressComPortEvent = true;

                comboBoxComPorts.Items.Clear();
                foreach (var p in ports)
                    comboBoxComPorts.Items.Add(p);

                string pick =
                    ports.FirstOrDefault(p => string.Equals(p, prevSelected, StringComparison.OrdinalIgnoreCase))
                    ?? ports.FirstOrDefault(p => string.Equals(p, "COM1", StringComparison.OrdinalIgnoreCase))
                    ?? (ports.Count > 0 ? ports[0] : "COM1");

                comboBoxComPorts.SelectedItem = pick;
                if (comboBoxComPorts.SelectedItem == null)
                    comboBoxComPorts.Text = pick;

                _selectedComPort = pick;

                _suppressComPortEvent = false;

                LogDebug("InitComPortsCombo selected: " + _selectedComPort);

                if (_scalePort != null && !string.Equals(prevSelected, _selectedComPort, StringComparison.OrdinalIgnoreCase))
                    ReconnectScalePort();
            }
            catch (Exception ex)
            {
                _suppressComPortEvent = false;

                _selectedComPort = "COM1";
                if (comboBoxComPorts != null) comboBoxComPorts.Text = "COM1";
                LogDebug("InitComPortsCombo error: " + ex.Message);
            }
        }

        private void comboBoxComPorts_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (_suppressComPortEvent) return;

            if (comboBoxComPorts == null) return;
            if (comboBoxComPorts.SelectedItem == null) return;

            string newPort = comboBoxComPorts.SelectedItem.ToString();
            if (string.Equals(newPort, _selectedComPort, StringComparison.OrdinalIgnoreCase))
                return;

            _selectedComPort = newPort;
            LogDebug("COM changed to: " + _selectedComPort);

            ReconnectScalePort();
        }

        // =========================
        // Timer1：顯示系統時間 + 重連檢查
        // =========================
        private void InitTimer1()
        {
            if (timer1 == null) return;

            timer1.Interval = 1000;
            timer1.Tick -= timer1_Tick;
            timer1.Tick += timer1_Tick;
            timer1.Start();
        }

        private void timer1_Tick(object sender, EventArgs e)
        {
            if (lblRealTime != null)
                lblRealTime.Text = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            _reconnectTickCounter++;
            if (_reconnectTickCounter >= 5)
            {
                _reconnectTickCounter = 0;
                EnsureScalePortConnected();
            }
        }

        // =========================
        // SerialPort：秤重機連線與讀值
        // =========================
        private void InitScaleSerial()
        {
            try
            {
                BuildScalePort(_selectedComPort);
                TryOpenScalePort();
                LogDebug($"ScalePort init: {_selectedComPort}, {ScaleBaudRate}, Open={(_scalePort != null && _scalePort.IsOpen)}");
            }
            catch (Exception ex)
            {
                LogDebug("InitScaleSerial error: " + ex.Message);
            }
        }

        private void BuildScalePort(string portName)
        {
            try
            {
                if (_scalePort != null)
                {
                    _scalePort.DataReceived -= ScalePort_DataReceived;
                    if (_scalePort.IsOpen) _scalePort.Close();
                    _scalePort.Dispose();
                    _scalePort = null;
                }
            }
            catch { }

            _scalePort = new SerialPort(portName, ScaleBaudRate, ScaleParity, ScaleDataBits, ScaleStopBits);
            _scalePort.NewLine = ScaleNewLine;
            _scalePort.Encoding = Encoding.ASCII;
            _scalePort.DataReceived += ScalePort_DataReceived;

            lock (_rxLock)
            {
                _rxBuffer.Clear();
            }
        }

        private void ReconnectScalePort()
        {
            try
            {
                BuildScalePort(_selectedComPort);
                TryOpenScalePort();
                LogDebug($"ReconnectScalePort: {_selectedComPort}, Open={(_scalePort != null && _scalePort.IsOpen)}");
            }
            catch (Exception ex)
            {
                LogDebug("ReconnectScalePort error: " + ex.Message);
            }
        }

        private void EnsureScalePortConnected()
        {
            try
            {
                if (_scalePort == null)
                {
                    BuildScalePort(_selectedComPort);
                    TryOpenScalePort();
                    return;
                }

                if (_scalePort.IsOpen) return;

                TryOpenScalePort();
                LogDebug($"EnsureScalePortConnected: TryOpen, Port={_selectedComPort}, Open={_scalePort.IsOpen}");
            }
            catch (Exception ex)
            {
                LogDebug("EnsureScalePortConnected error: " + ex.Message);
            }
        }

        private void TryOpenScalePort()
        {
            try
            {
                if (_scalePort == null) return;
                if (_scalePort.IsOpen) return;

                _scalePort.Open();
            }
            catch (Exception ex)
            {
                LogDebug("TryOpenScalePort error: " + ex.Message);
            }
        }

        private void ScalePort_DataReceived(object sender, SerialDataReceivedEventArgs e)
        {
            try
            {
                if (_scalePort == null || !_scalePort.IsOpen) return;

                string incoming = _scalePort.ReadExisting();
                if (string.IsNullOrEmpty(incoming)) return;

                lock (_rxLock)
                {
                    _rxBuffer.Append(incoming);

                    string all = _rxBuffer.ToString();
                    string nl = _scalePort.NewLine;

                    int idx;
                    while ((idx = all.IndexOf(nl, StringComparison.Ordinal)) >= 0)
                    {
                        string line = all.Substring(0, idx);
                        all = all.Substring(idx + nl.Length);

                        ProcessScaleLine(line);
                    }

                    _rxBuffer.Clear();
                    _rxBuffer.Append(all);
                }
            }
            catch (Exception ex)
            {
                LogDebug("ScalePort_DataReceived error: " + ex.Message);
            }
        }

        private void ProcessScaleLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;

            var now = DateTime.Now;
            if ((now - _lastWeightUiUpdate).TotalMilliseconds < WeightUiUpdateMinIntervalMs)
                return;

            var matches = WeightNumberRegex.Matches(line);
            if (matches == null || matches.Count == 0)
                return;

            string numberText = matches[matches.Count - 1].Value;
            if (!TryParseWeight(numberText, out double weight))
                return;

            _lastWeightUiUpdate = now;

            if (txtWeightNow != null && txtWeightNow.IsHandleCreated)
            {
                try
                {
                    txtWeightNow.BeginInvoke((Action)(() =>
                    {
                        txtWeightNow.Text = weight.ToString("0.###", CultureInfo.InvariantCulture);

                        // 即時比對：秤重更新就立即比對（不寫 CSV）
                        UpdateRealtimeCompareIfNeeded();
                    }));
                }
                catch { }
            }
        }

        private void Form1_FormClosing(object sender, FormClosingEventArgs e)
        {
            try
            {
                if (_scalePort != null)
                {
                    _scalePort.DataReceived -= ScalePort_DataReceived;
                    if (_scalePort.IsOpen) _scalePort.Close();
                    _scalePort.Dispose();
                    _scalePort = null;
                }
            }
            catch { }
        }

        // =========================
        // 掃碼 -> API -> (非即時模式)比對 -> (非即時模式)寫CSV
        // =========================
        private async void txtBoxSN_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;

            e.Handled = true;
            e.SuppressKeyPress = true;

            await ProcessCartonAsync();
        }

        private async Task ProcessCartonAsync()
        {
            int myToken = Interlocked.Increment(ref _processToken);

            string cartonSn = NormalizeScanText(txtBoxSN != null ? txtBoxSN.Text : "");

            if (txtWeightRecord != null) txtWeightRecord.Text = string.Empty;

            if (!IsValidCartonSn(cartonSn))
            {
                if (myToken != Volatile.Read(ref _processToken)) return;

                SetResult("箱號不符", isOk: false);

                // 即時模式：不留 CSV
                if (!IsRealtimeMode())
                    AppendResultToCsv(cartonSn, TryGetNowWeightNullable(), null, "", "箱號不符");

                FocusSnBox(true);
                return;
            }

            CartonWeightDto record = await GetCartonWeightFromApiAsync(cartonSn);

            if (myToken != Volatile.Read(ref _processToken)) return;

            if (record == null)
            {
                SetResult("箱號不符", isOk: false);

                if (!IsRealtimeMode())
                    AppendResultToCsv(cartonSn, TryGetNowWeightNullable(), null, "", "箱號不符");

                FocusSnBox(true);
                return;
            }

            string apiCarton = NormalizeScanText(record.CartonNumber);
            if (!string.Equals(apiCarton, cartonSn, StringComparison.OrdinalIgnoreCase))
            {
                SetResult("箱號不符", isOk: false);

                if (!IsRealtimeMode())
                    AppendResultToCsv(cartonSn, TryGetNowWeightNullable(), null, record.TestingTime ?? "", "箱號不符");

                FocusSnBox(true);
                return;
            }

            if (!TryParseWeight(record.WeightValue, out double apiW))
            {
                SetResult("重量不符", isOk: false);

                if (!IsRealtimeMode())
                    AppendResultToCsv(cartonSn, TryGetNowWeightNullable(), null, record.TestingTime ?? "", "重量不符");

                FocusSnBox(true);
                return;
            }

            // 顯示記錄重量
            if (txtWeightRecord != null)
                txtWeightRecord.Text = apiW.ToString("0.###", CultureInfo.InvariantCulture);

            // 成功取得記錄重量後，開放勾選即時比對（需求：預設 disable）
            if (chkRealTime != null && !chkRealTime.Enabled)
                chkRealTime.Enabled = true;

            // 即時模式：不在這裡做一次性比對、不寫 CSV，只做即時更新
            if (IsRealtimeMode())
            {
                UpdateRealtimeCompareIfNeeded();
                FocusSnBox(true);
                return;
            }

            // 非即時模式：做一次性比對並寫 CSV
            if (!TryParseWeight(txtWeightNow != null ? txtWeightNow.Text : "", out double nowWeight))
            {
                SetResult("重量不符", isOk: false);
                AppendResultToCsv(cartonSn, null, apiW, record.TestingTime ?? "", "重量不符");
                FocusSnBox(true);
                return;
            }

            bool matched = Math.Abs(nowWeight - apiW) <= WeightToleranceKg;
            string resultText = matched ? "重量相符" : "重量不符";
            SetResult(resultText, isOk: matched);

            AppendResultToCsv(cartonSn, nowWeight, apiW, record.TestingTime ?? "", resultText);
            FocusSnBox(true);
        }

        private double? TryGetNowWeightNullable()
        {
            if (txtWeightNow == null) return null;
            if (TryParseWeight(txtWeightNow.Text, out double w)) return w;
            return null;
        }

        private bool IsValidCartonSn(string sn)
        {
            if (string.IsNullOrWhiteSpace(sn)) return false;
            return CartonSnRegex.IsMatch(sn);
        }

        private void SetResult(string message, bool isOk)
        {
            if (lblCheckResult == null) return;
            lblCheckResult.Text = message;
            lblCheckResult.ForeColor = isOk ? Color.LimeGreen : Color.OrangeRed;
        }

        private void FocusSnBox(bool selectAll)
        {
            if (txtBoxSN == null) return;
            txtBoxSN.Focus();
            if (selectAll) txtBoxSN.SelectAll();
        }

        private async Task<CartonWeightDto> GetCartonWeightFromApiAsync(string cartonSn)
        {
            try
            {
                string url = $"{ApiBaseUrl}?cn={Uri.EscapeDataString(cartonSn)}";
                LogDebug("API GET: " + url);

                using (HttpResponseMessage resp = await _httpClient.GetAsync(url))
                {
                    string json = await resp.Content.ReadAsStringAsync();
                    LogDebug("API Status: " + (int)resp.StatusCode + " Body: " + json);

                    if (!resp.IsSuccessStatusCode) return null;
                    if (string.IsNullOrWhiteSpace(json)) return null;

                    List<CartonWeightDto> list = DeserializeJsonList<CartonWeightDto>(json);
                    if (list == null || list.Count == 0) return null;

                    return list[0];
                }
            }
            catch (Exception ex)
            {
                LogDebug("GetCartonWeightFromApiAsync error: " + ex.Message);
                return null;
            }
        }

        private static List<T> DeserializeJsonList<T>(string json)
        {
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                using (var ms = new MemoryStream(bytes))
                {
                    var ser = new DataContractJsonSerializer(typeof(List<T>));
                    return ser.ReadObject(ms) as List<T>;
                }
            }
            catch
            {
                return null;
            }
        }

        private static string NormalizeScanText(string input)
        {
            if (input == null) return string.Empty;
            string s = new string(input.Where(c => !char.IsControl(c)).ToArray());
            s = s.Trim().Trim('\u00A0', '\u2007', '\u202F', '\u3000');
            return s;
        }

        private static bool TryParseWeight(string text, out double value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;

            string s = text.Trim();

            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                return true;

            if (double.TryParse(s, NumberStyles.Float, CultureInfo.CurrentCulture, out value))
                return true;

            s = s.Replace(",", ".");
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                return true;

            return false;
        }

        // =========================
        // CSV：/report/Scale_oba_yymmdd.csv
        // 注意：即時模式不會呼叫 AppendResultToCsv
        // =========================
        private void AppendResultToCsv(string cartonSn, double? nowWeightKg, double? apiWeightKg, string apiTestingTime, string result)
        {
            try
            {
                string reportDir = GetReportFolderPath();
                Directory.CreateDirectory(reportDir);

                string yymmdd = DateTime.Now.ToString("yyMMdd");
                string filePath = Path.Combine(reportDir, $"Scale_oba_{yymmdd}.csv");

                bool needHeader = !File.Exists(filePath);

                using (var fs = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.Read))
                using (var sw = new StreamWriter(fs, Encoding.UTF8))
                {
                    if (needHeader)
                        sw.WriteLine("Time,CartonSN,NowWeightKg,ApiWeightKg,ApiTestingTime,Result");

                    string time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    string nowStr = nowWeightKg.HasValue ? nowWeightKg.Value.ToString("0.###", CultureInfo.InvariantCulture) : "";
                    string apiStr = apiWeightKg.HasValue ? apiWeightKg.Value.ToString("0.###", CultureInfo.InvariantCulture) : "";

                    sw.WriteLine(string.Join(",",
                        CsvEscape(time),
                        CsvEscape(cartonSn ?? ""),
                        CsvEscape(nowStr),
                        CsvEscape(apiStr),
                        CsvEscape(apiTestingTime ?? ""),
                        CsvEscape(result ?? "")
                    ));
                }
            }
            catch
            {
            }
        }

        private static string CsvEscape(string s)
        {
            if (s == null) return "";
            bool needQuote = s.Contains(",") || s.Contains("\"") || s.Contains("\r") || s.Contains("\n");
            if (s.Contains("\"")) s = s.Replace("\"", "\"\"");
            return needQuote ? $"\"{s}\"" : s;
        }

        // DEBUG / RELEASE 路徑切換
        private static string GetReportFolderPath()
        {
#if DEBUG
            return Path.Combine(Application.StartupPath, @"..\..\report");
#else
            return Path.Combine(Application.StartupPath, "report");
#endif
        }

        private void LogDebug(string msg)
        {
            try
            {
                string reportDir = GetReportFolderPath();
                Directory.CreateDirectory(reportDir);

                string yymmdd = DateTime.Now.ToString("yyMMdd");
                string logPath = Path.Combine(reportDir, $"scale_debug_{yymmdd}.log");

                File.AppendAllText(logPath,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch
            {
            }
        }

        [DataContract]
        private class CartonWeightDto
        {
            [DataMember(Name = "CartonNumber")]
            public string CartonNumber { get; set; }

            [DataMember(Name = "WeightValue")]
            public string WeightValue { get; set; }

            [DataMember(Name = "TestingTime")]
            public string TestingTime { get; set; }
        }
    }
}
