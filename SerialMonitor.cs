using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

[assembly: AssemblyTitle("ESP32 Monitor")]
[assembly: AssemblyDescription("Prosty monitor portu szeregowego dla ESP32")]
[assembly: AssemblyCompany("")]
[assembly: AssemblyProduct("ESP32 Monitor")]
[assembly: AssemblyCopyright("")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace Esp32SerialMonitor
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate (object sender, System.Threading.ThreadExceptionEventArgs e)
            {
                MessageBox.Show(
                    "Wystąpił nieoczekiwany błąd:\n\n" + e.Exception.Message,
                    "ESP32 Monitor",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            };

            Application.Run(new MainForm());
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly ComboBox portComboBox;
        private readonly ComboBox baudComboBox;
        private readonly Button connectButton;
        private readonly Button refreshButton;
        private readonly Label statusLabel;
        private readonly RichTextBox outputTextBox;
        private readonly TextBox inputTextBox;
        private readonly Button sendButton;
        private readonly Button clearButton;
        private readonly Button remoteShareButton;
        private readonly Label remoteStatusLabel;
        private readonly Timer portRefreshTimer;
        private readonly SerialPort serialPort;
        private readonly RemoteMonitorService remoteMonitorService;
        private readonly object receiveLock = new object();

        private bool isClosing;
        private bool closeCleanupStarted;
        private bool closeCleanupCompleted;
        private bool systemShutdownRequested;
        private System.Threading.CancellationTokenSource closeCancellation;

        public MainForm()
        {
            Text = "ESP32 Monitor";
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(720, 500);
            ClientSize = new Size(900, 620);
            BackColor = Color.FromArgb(245, 247, 250);
            Font = new Font("Segoe UI", 10F, FontStyle.Regular, GraphicsUnit.Point);

            serialPort = new SerialPort();
            serialPort.Encoding = new UTF8Encoding(false);
            serialPort.NewLine = "\n";
            serialPort.ReadTimeout = 500;
            serialPort.WriteTimeout = 1000;
            serialPort.DataReceived += SerialPortDataReceived;
            serialPort.ErrorReceived += SerialPortErrorReceived;

            remoteMonitorService = new RemoteMonitorService();
            remoteMonitorService.StateChanged += RemoteMonitorStateChanged;
            remoteMonitorService.DiagnosticMessage += RemoteMonitorDiagnosticMessage;
            remoteMonitorService.QueueOverflowed += RemoteMonitorQueueOverflowed;
            remoteMonitorService.SessionExpiring += RemoteMonitorSessionExpiring;

            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.Padding = new Padding(18);
            root.ColumnCount = 1;
            root.RowCount = 5;
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            TableLayoutPanel headerLayout = new TableLayoutPanel();
            headerLayout.Dock = DockStyle.Top;
            headerLayout.Height = 72;
            headerLayout.ColumnCount = 2;
            headerLayout.RowCount = 1;
            headerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            headerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72F));
            headerLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            headerLayout.Margin = new Padding(0, 0, 0, 12);
            root.Controls.Add(headerLayout, 0, 0);

            Label titleLabel = new Label();
            titleLabel.Text = "ESP32 Monitor";
            titleLabel.Font = new Font("Segoe UI Semibold", 20F, FontStyle.Bold, GraphicsUnit.Point);
            titleLabel.ForeColor = Color.FromArgb(24, 36, 51);
            titleLabel.AutoSize = true;
            titleLabel.Anchor = AnchorStyles.Left;
            titleLabel.Margin = new Padding(0);
            headerLayout.Controls.Add(titleLabel, 0, 0);

            PictureBox companyLogo = new PictureBox();
            companyLogo.AccessibleName = "Logo firmy King of the Lock";
            companyLogo.Dock = DockStyle.Fill;
            companyLogo.SizeMode = PictureBoxSizeMode.Zoom;
            companyLogo.Margin = new Padding(4, 0, 0, 0);
            companyLogo.Image = LoadEmbeddedLogo();
            headerLayout.Controls.Add(companyLogo, 1, 0);

            Panel connectionCard = new Panel();
            connectionCard.Dock = DockStyle.Top;
            connectionCard.Height = 92;
            connectionCard.BackColor = Color.White;
            connectionCard.Padding = new Padding(14);
            connectionCard.Margin = new Padding(0, 0, 0, 12);
            root.Controls.Add(connectionCard, 0, 1);

            TableLayoutPanel connectionLayout = new TableLayoutPanel();
            connectionLayout.Dock = DockStyle.Fill;
            connectionLayout.ColumnCount = 7;
            connectionLayout.RowCount = 2;
            connectionLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55F));
            connectionLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 42F));
            connectionLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 18F));
            connectionLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45F));
            connectionLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 18F));
            connectionLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 142F));
            connectionLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 138F));
            connectionLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 25F));
            connectionLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 39F));
            connectionCard.Controls.Add(connectionLayout);

            Label portLabel = CreateFieldLabel("Port");
            connectionLayout.Controls.Add(portLabel, 0, 0);

            Label baudLabel = CreateFieldLabel("Prędkość (baud)");
            connectionLayout.Controls.Add(baudLabel, 3, 0);

            statusLabel = new Label();
            statusLabel.AutoSize = false;
            statusLabel.Dock = DockStyle.Fill;
            statusLabel.TextAlign = ContentAlignment.MiddleRight;
            statusLabel.Text = "●  Rozłączono";
            statusLabel.ForeColor = Color.FromArgb(112, 122, 134);
            statusLabel.Font = new Font("Segoe UI Semibold", 9.5F, FontStyle.Bold, GraphicsUnit.Point);
            statusLabel.Margin = new Padding(4, 0, 0, 0);
            connectionLayout.SetColumnSpan(statusLabel, 2);
            connectionLayout.Controls.Add(statusLabel, 5, 0);

            portComboBox = CreateComboBox();
            portComboBox.AccessibleName = "Port szeregowy";
            connectionLayout.Controls.Add(portComboBox, 0, 1);

            refreshButton = new Button();
            refreshButton.Text = "↻";
            refreshButton.AccessibleName = "Odśwież listę portów";
            refreshButton.Dock = DockStyle.Fill;
            refreshButton.FlatStyle = FlatStyle.Flat;
            refreshButton.FlatAppearance.BorderColor = Color.FromArgb(207, 214, 223);
            refreshButton.BackColor = Color.FromArgb(245, 247, 250);
            refreshButton.ForeColor = Color.FromArgb(45, 60, 78);
            refreshButton.Font = new Font("Segoe UI", 14F, FontStyle.Regular, GraphicsUnit.Point);
            refreshButton.Margin = new Padding(6, 0, 0, 0);
            refreshButton.Click += delegate { RefreshPorts(true); };
            connectionLayout.Controls.Add(refreshButton, 1, 1);

            baudComboBox = CreateComboBox();
            baudComboBox.AccessibleName = "Prędkość transmisji";
            baudComboBox.Items.Add("9200");
            baudComboBox.Items.Add("115200");
            baudComboBox.SelectedItem = "115200";
            connectionLayout.Controls.Add(baudComboBox, 3, 1);

            connectButton = CreatePrimaryButton("Połącz");
            connectButton.Click += ConnectButtonClick;
            connectionLayout.Controls.Add(connectButton, 5, 1);

            clearButton = CreateSecondaryButton("Wyczyść");
            clearButton.Click += delegate { outputTextBox.Clear(); };
            connectionLayout.Controls.Add(clearButton, 6, 1);

            Panel remoteCard = new Panel();
            remoteCard.Dock = DockStyle.Top;
            remoteCard.Height = 68;
            remoteCard.BackColor = Color.White;
            remoteCard.Padding = new Padding(14);
            remoteCard.Margin = new Padding(0, 0, 0, 12);
            root.Controls.Add(remoteCard, 0, 2);

            TableLayoutPanel remoteLayout = new TableLayoutPanel();
            remoteLayout.Dock = DockStyle.Fill;
            remoteLayout.ColumnCount = 3;
            remoteLayout.RowCount = 1;
            remoteLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 155F));
            remoteLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            remoteLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210F));
            remoteCard.Controls.Add(remoteLayout);

            Label remoteTitleLabel = CreateFieldLabel("Zdalny podgląd");
            remoteTitleLabel.Anchor = AnchorStyles.Left;
            remoteLayout.Controls.Add(remoteTitleLabel, 0, 0);

            remoteStatusLabel = new Label();
            remoteStatusLabel.Dock = DockStyle.Fill;
            remoteStatusLabel.TextAlign = ContentAlignment.MiddleLeft;
            remoteStatusLabel.Text = "Podgląd wyłączony";
            remoteStatusLabel.ForeColor = Color.FromArgb(112, 122, 134);
            remoteStatusLabel.Font = new Font("Segoe UI Semibold", 9.5F, FontStyle.Bold, GraphicsUnit.Point);
            remoteLayout.Controls.Add(remoteStatusLabel, 1, 0);

            remoteShareButton = CreatePrimaryButton("Udostępnij podgląd");
            remoteShareButton.Enabled = false;
            remoteShareButton.Click += RemoteShareButtonClick;
            remoteLayout.Controls.Add(remoteShareButton, 2, 0);

            Panel outputCard = new Panel();
            outputCard.Dock = DockStyle.Fill;
            outputCard.BackColor = Color.White;
            outputCard.Padding = new Padding(1);
            outputCard.Margin = new Padding(0, 0, 0, 12);
            root.Controls.Add(outputCard, 0, 3);

            outputTextBox = new RichTextBox();
            outputTextBox.Dock = DockStyle.Fill;
            outputTextBox.ReadOnly = true;
            outputTextBox.BorderStyle = BorderStyle.None;
            outputTextBox.BackColor = Color.FromArgb(20, 27, 36);
            outputTextBox.ForeColor = Color.FromArgb(226, 232, 240);
            outputTextBox.Font = new Font("Consolas", 10.5F, FontStyle.Regular, GraphicsUnit.Point);
            outputTextBox.WordWrap = true;
            outputTextBox.DetectUrls = false;
            outputTextBox.Margin = new Padding(0);
            outputCard.Controls.Add(outputTextBox);

            TableLayoutPanel sendLayout = new TableLayoutPanel();
            sendLayout.Dock = DockStyle.Fill;
            sendLayout.AutoSize = true;
            sendLayout.ColumnCount = 2;
            sendLayout.RowCount = 2;
            sendLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            sendLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 142F));
            sendLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            sendLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42F));
            sendLayout.Margin = new Padding(0);
            root.Controls.Add(sendLayout, 0, 4);

            Label sendLabel = CreateFieldLabel("Wyślij do ESP32");
            sendLabel.Margin = new Padding(0, 0, 0, 6);
            sendLayout.SetColumnSpan(sendLabel, 2);
            sendLayout.Controls.Add(sendLabel, 0, 0);

            inputTextBox = new TextBox();
            inputTextBox.Dock = DockStyle.Fill;
            inputTextBox.BorderStyle = BorderStyle.FixedSingle;
            inputTextBox.Font = new Font("Segoe UI", 11F, FontStyle.Regular, GraphicsUnit.Point);
            inputTextBox.Margin = new Padding(0, 0, 10, 0);
            inputTextBox.Enabled = false;
            inputTextBox.KeyDown += InputTextBoxKeyDown;
            sendLayout.Controls.Add(inputTextBox, 0, 1);

            sendButton = CreatePrimaryButton("Wyślij");
            sendButton.Enabled = false;
            sendButton.Click += delegate { SendCurrentText(); };
            sendLayout.Controls.Add(sendButton, 1, 1);

            ToolTip toolTip = new ToolTip();
            toolTip.SetToolTip(refreshButton, "Odśwież listę dostępnych portów COM");
            toolTip.SetToolTip(inputTextBox, "Naciśnij Enter, aby wysłać");

            AcceptButton = sendButton;
            FormClosing += MainFormClosing;

            portRefreshTimer = new Timer();
            portRefreshTimer.Interval = 1500;
            portRefreshTimer.Tick += delegate { RefreshPorts(false); };
            portRefreshTimer.Start();

            RefreshPorts(false);
            AppendSystemMessage("Wybierz port COM i kliknij „Połącz”.");
        }

        private static Image LoadEmbeddedLogo()
        {
            using (Stream logoStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("KotlLogo"))
            {
                if (logoStream == null)
                {
                    return null;
                }

                using (Image embeddedImage = Image.FromStream(logoStream))
                {
                    return new Bitmap(embeddedImage);
                }
            }
        }

        private static Label CreateFieldLabel(string text)
        {
            Label label = new Label();
            label.Text = text;
            label.AutoSize = true;
            label.ForeColor = Color.FromArgb(70, 83, 99);
            label.Font = new Font("Segoe UI Semibold", 9F, FontStyle.Bold, GraphicsUnit.Point);
            label.Margin = new Padding(0, 0, 0, 4);
            return label;
        }

        private static ComboBox CreateComboBox()
        {
            ComboBox comboBox = new ComboBox();
            comboBox.Dock = DockStyle.Fill;
            comboBox.DropDownStyle = ComboBoxStyle.DropDownList;
            comboBox.FlatStyle = FlatStyle.Flat;
            comboBox.Font = new Font("Segoe UI", 11F, FontStyle.Regular, GraphicsUnit.Point);
            comboBox.Margin = new Padding(0);
            return comboBox;
        }

        private static Button CreatePrimaryButton(string text)
        {
            Button button = new Button();
            button.Text = text;
            button.Dock = DockStyle.Fill;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 0;
            button.BackColor = Color.FromArgb(34, 111, 219);
            button.ForeColor = Color.White;
            button.Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold, GraphicsUnit.Point);
            button.Cursor = Cursors.Hand;
            button.Margin = new Padding(0);
            return button;
        }

        private static Button CreateSecondaryButton(string text)
        {
            Button button = new Button();
            button.Text = text;
            button.Dock = DockStyle.Fill;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = Color.FromArgb(207, 214, 223);
            button.BackColor = Color.FromArgb(245, 247, 250);
            button.ForeColor = Color.FromArgb(45, 60, 78);
            button.Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold, GraphicsUnit.Point);
            button.Cursor = Cursors.Hand;
            button.Margin = new Padding(10, 0, 0, 0);
            return button;
        }

        private void RefreshPorts(bool showMessageWhenEmpty)
        {
            string[] ports = SerialPort.GetPortNames()
                .OrderBy(PortSortKey)
                .ToArray();

            string selectedPort = portComboBox.SelectedItem as string;
            bool unchanged = portComboBox.Items.Count == ports.Length;

            if (unchanged)
            {
                for (int i = 0; i < ports.Length; i++)
                {
                    if (!String.Equals(portComboBox.Items[i] as string, ports[i], StringComparison.OrdinalIgnoreCase))
                    {
                        unchanged = false;
                        break;
                    }
                }
            }

            if (!unchanged && !serialPort.IsOpen)
            {
                portComboBox.BeginUpdate();
                portComboBox.Items.Clear();
                portComboBox.Items.AddRange(ports);
                portComboBox.EndUpdate();

                if (!String.IsNullOrEmpty(selectedPort) && ports.Contains(selectedPort))
                {
                    portComboBox.SelectedItem = selectedPort;
                }
                else if (ports.Length > 0)
                {
                    portComboBox.SelectedIndex = 0;
                }
            }

            if (serialPort.IsOpen && !ports.Contains(serialPort.PortName))
            {
                Disconnect("Port " + serialPort.PortName + " został odłączony.");
                RefreshPorts(false);
                return;
            }

            if (showMessageWhenEmpty && ports.Length == 0)
            {
                MessageBox.Show(
                    "Nie znaleziono żadnego portu COM.\n\nPodłącz ESP32 przewodem USB i spróbuj ponownie.",
                    "Brak portów",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            UpdateConnectAvailability();
        }

        private static int PortSortKey(string portName)
        {
            int number;
            if (portName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) &&
                Int32.TryParse(portName.Substring(3), out number))
            {
                return number;
            }

            return Int32.MaxValue;
        }

        private void ConnectButtonClick(object sender, EventArgs e)
        {
            if (serialPort.IsOpen)
            {
                Disconnect("Rozłączono.");
                return;
            }

            string selectedPort = portComboBox.SelectedItem as string;
            string selectedBaud = baudComboBox.SelectedItem as string;
            int baudRate;

            if (String.IsNullOrEmpty(selectedPort))
            {
                MessageBox.Show(
                    "Nie znaleziono portu COM. Podłącz ESP32 przewodem USB i kliknij przycisk odświeżania.",
                    "Wybierz port",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            if (!Int32.TryParse(selectedBaud, out baudRate))
            {
                baudRate = 115200;
            }

            try
            {
                serialPort.PortName = selectedPort;
                serialPort.BaudRate = baudRate;
                serialPort.DataBits = 8;
                serialPort.Parity = Parity.None;
                serialPort.StopBits = StopBits.One;
                serialPort.Handshake = Handshake.None;
                serialPort.DtrEnable = false;
                serialPort.RtsEnable = false;
                serialPort.Open();

                SetConnectedState(true);
                AppendSystemMessage("Połączono z " + selectedPort + " przy " + baudRate + " baud.");
                inputTextBox.Focus();
            }
            catch (UnauthorizedAccessException)
            {
                ShowConnectionError(
                    "Port " + selectedPort + " jest zajęty przez inny program.\n\n" +
                    "Zamknij Arduino Serial Monitor lub inną aplikację korzystającą z tego portu.");
            }
            catch (Exception ex)
            {
                ShowConnectionError("Nie udało się otworzyć portu " + selectedPort + ".\n\n" + ex.Message);
            }
        }

        private void SetConnectedState(bool connected)
        {
            portComboBox.Enabled = !connected;
            baudComboBox.Enabled = !connected;
            refreshButton.Enabled = !connected;
            inputTextBox.Enabled = connected;
            sendButton.Enabled = connected;
            remoteShareButton.Enabled = connected;
            clearButton.Enabled = true;
            connectButton.Enabled = connected || portComboBox.Items.Count > 0;
            connectButton.Text = connected ? "Rozłącz" : "Połącz";
            connectButton.BackColor = connected
                ? Color.FromArgb(211, 62, 62)
                : Color.FromArgb(34, 111, 219);
            statusLabel.Text = connected ? "●  Połączono" : "●  Rozłączono";
            statusLabel.ForeColor = connected
                ? Color.FromArgb(31, 142, 82)
                : Color.FromArgb(112, 122, 134);
        }

        private void UpdateConnectAvailability()
        {
            if (!serialPort.IsOpen)
            {
                connectButton.Enabled = portComboBox.Items.Count > 0;
            }
        }

        private void Disconnect(string message)
        {
            StopRemoteMonitor();
            try
            {
                if (serialPort.IsOpen)
                {
                    serialPort.Close();
                }
            }
            catch
            {
                // Port mógł zostać fizycznie odłączony. Stan interfejsu i tak trzeba przywrócić.
            }

            SetConnectedState(false);
            if (!String.IsNullOrEmpty(message))
            {
                AppendSystemMessage(message);
            }
        }

        private void SerialPortDataReceived(object sender, SerialDataReceivedEventArgs e)
        {
            if (isClosing)
            {
                return;
            }

            try
            {
                string received;
                lock (receiveLock)
                {
                    received = serialPort.ReadExisting();
                }

                if (!String.IsNullOrEmpty(received) && !isClosing && IsHandleCreated)
                {
                    if (remoteMonitorService.IsActive)
                    {
                        remoteMonitorService.Enqueue(received);
                    }
                    BeginInvoke((MethodInvoker)delegate { AppendReceivedText(received); });
                }
            }
            catch (Exception ex)
            {
                if (!isClosing && IsHandleCreated)
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        Disconnect("Utracono połączenie: " + ex.Message);
                    });
                }
            }
        }

        private void SerialPortErrorReceived(object sender, SerialErrorReceivedEventArgs e)
        {
            if (!isClosing && IsHandleCreated)
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    AppendSystemMessage("Błąd transmisji: " + e.EventType);
                });
            }
        }

        private void AppendReceivedText(string text)
        {
            outputTextBox.SelectionStart = outputTextBox.TextLength;
            outputTextBox.SelectionLength = 0;
            outputTextBox.SelectionColor = Color.FromArgb(226, 232, 240);
            outputTextBox.AppendText(text);
            outputTextBox.SelectionStart = outputTextBox.TextLength;
            outputTextBox.ScrollToCaret();
        }

        private void AppendSystemMessage(string message)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message + Environment.NewLine;
            outputTextBox.SelectionStart = outputTextBox.TextLength;
            outputTextBox.SelectionLength = 0;
            outputTextBox.SelectionColor = Color.FromArgb(99, 179, 237);
            outputTextBox.AppendText(line);
            outputTextBox.SelectionColor = outputTextBox.ForeColor;
            outputTextBox.SelectionStart = outputTextBox.TextLength;
            outputTextBox.ScrollToCaret();
        }

        private void InputTextBoxKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                SendCurrentText();
            }
        }

        private void SendCurrentText()
        {
            if (!serialPort.IsOpen)
            {
                return;
            }

            string text = inputTextBox.Text;
            if (String.IsNullOrEmpty(text))
            {
                return;
            }

            try
            {
                serialPort.WriteLine(text);
                inputTextBox.Clear();
                inputTextBox.Focus();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Nie udało się wysłać danych:\n\n" + ex.Message,
                    "Błąd wysyłania",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private void ShowConnectionError(string message)
        {
            Disconnect(null);
            MessageBox.Show(
                message,
                "Błąd połączenia",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }

        private void RemoteShareButtonClick(object sender, EventArgs e)
        {
            if (remoteMonitorService.IsActive)
            {
                StopRemoteMonitor();
                return;
            }

            if (!serialPort.IsOpen)
            {
                return;
            }

            remoteMonitorService.Start();
        }

        private async void StopRemoteMonitor()
        {
            if (!remoteMonitorService.IsActive)
            {
                return;
            }

            remoteShareButton.Enabled = false;
            try
            {
                using (System.Threading.CancellationTokenSource stopTimeout =
                    new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10)))
                {
                    await remoteMonitorService.StopAsync(stopTimeout.Token);
                }
            }
            catch (OperationCanceledException)
            {
                ShowRemoteNotice("Zakończono podgląd bez wysłania całej oczekującej kolejki.");
            }
            catch (Exception ex)
            {
                ShowRemoteNotice("Nie udało się poprawnie zakończyć zdalnego podglądu: " + ex.Message);
            }
        }

        private void RemoteMonitorStateChanged(RemoteMonitorState state)
        {
            if (isClosing || !IsHandleCreated)
            {
                return;
            }

            BeginInvoke((MethodInvoker)delegate
            {
                if (state == RemoteMonitorState.Stopped)
                {
                    remoteShareButton.Text = "Udostępnij podgląd";
                    remoteShareButton.Enabled = serialPort.IsOpen;
                    remoteStatusLabel.Text = "Podgląd wyłączony";
                    remoteStatusLabel.ForeColor = Color.FromArgb(112, 122, 134);
                }
                else
                {
                    remoteShareButton.Text = "Zakończ udostępnianie";
                    remoteShareButton.Enabled = true;
                    remoteStatusLabel.Text = state == RemoteMonitorState.Connected
                        ? "● Podgląd aktywny"
                        : "● Błąd wysyłania — ponawianie";
                    remoteStatusLabel.ForeColor = state == RemoteMonitorState.Connected
                        ? Color.FromArgb(31, 142, 82)
                        : Color.FromArgb(205, 130, 22);
                }
            });
        }

        private void RemoteMonitorQueueOverflowed()
        {
            ShowRemoteNotice("Utracono najstarszy fragment zdalnego logu — kolejka jest pełna.");
        }

        private void RemoteMonitorDiagnosticMessage(string message)
        {
            ShowRemoteNotice(
                message + Environment.NewLine +
                "Pełny log: " + RemoteMonitorService.DiagnosticLogPath);
        }

        private void RemoteMonitorSessionExpiring()
        {
            ShowRemoteNotice("Zdalny podgląd zakończy się automatycznie za 5 minut.");
        }

        private void ShowRemoteNotice(string message)
        {
            if (!isClosing && IsHandleCreated)
            {
                BeginInvoke((MethodInvoker)delegate { AppendSystemMessage(message); });
            }
        }

        private async void MainFormClosing(object sender, FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.WindowsShutDown ||
                e.CloseReason == CloseReason.TaskManagerClosing)
            {
                systemShutdownRequested = true;
                isClosing = true;
                Enabled = false;
                portRefreshTimer.Stop();
                if (closeCancellation != null)
                {
                    closeCancellation.Cancel();
                }
                return;
            }

            if (closeCleanupCompleted)
            {
                return;
            }

            e.Cancel = true;
            if (closeCleanupStarted)
            {
                return;
            }

            closeCleanupStarted = true;
            isClosing = true;
            Enabled = false;
            portRefreshTimer.Stop();

            closeCancellation = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await remoteMonitorService.StopAsync(closeCancellation.Token);
            }
            catch
            {
                // Zamknięcie ma globalny limit czasu; niewysłana końcówka może zostać porzucona.
            }
            finally
            {
                closeCancellation.Dispose();
                closeCancellation = null;
            }

            if (systemShutdownRequested)
            {
                return;
            }

            remoteMonitorService.Dispose();

            try
            {
                serialPort.DataReceived -= SerialPortDataReceived;
                serialPort.ErrorReceived -= SerialPortErrorReceived;
                if (serialPort.IsOpen)
                {
                    serialPort.Close();
                }
                serialPort.Dispose();
            }
            catch
            {
                // Zamknięcie aplikacji powinno być bezproblemowe także po odłączeniu urządzenia.
            }

            closeCleanupCompleted = true;
            Close();
        }
    }
}
