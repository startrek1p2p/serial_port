using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Esp32SerialMonitor
{
    internal enum RemoteMonitorState
    {
        Stopped,
        Connected,
        Retrying
    }

    internal sealed class RemoteMonitorService : IDisposable
    {
        // Prywatny, stały adres przekazywany administratorowi poza repozytorium klienta.
        internal const string RemoteTopicUrl = "https://ntfy.sh/kotl-serial-069tjbkhj57qsrf3co24sxg08xyglhcq";

        private const int MaximumMessageBytes = 4096;
        private const int MaximumQueueBytes = 256 * 1024;
        private static readonly object DiagnosticLogLock = new object();
        private static readonly TimeSpan SessionDuration = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan ExpirationWarningTime = TimeSpan.FromMinutes(25);
        private static readonly HttpClient HttpClient = CreateHttpClient();

        private readonly object bufferLock = new object();
        private readonly StringBuilder buffer = new StringBuilder();
        private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        private readonly Timer timer;
        private bool active;
        private bool disposed;
        private bool expirationWarningRaised;
        private DateTime sessionStartedUtc;

        internal event Action<RemoteMonitorState> StateChanged;
        internal event Action<string> DiagnosticMessage;
        internal event Action QueueOverflowed;
        internal event Action SessionExpiring;

        internal static string DiagnosticLogPath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ESP32 Monitor",
                    "remote-monitor.log");
            }
        }

        internal bool IsActive
        {
            get
            {
                lock (bufferLock)
                {
                    return active;
                }
            }
        }

        internal RemoteMonitorService()
        {
            timer = new Timer(TimerTick, null, Timeout.Infinite, Timeout.Infinite);
        }

        internal void Start()
        {
            lock (bufferLock)
            {
                ThrowIfDisposed();
                buffer.Clear();
                active = true;
                expirationWarningRaised = false;
                sessionStartedUtc = DateTime.UtcNow;
            }

            WriteDiagnostic("Rozpoczęto sesję zdalnego podglądu.", false, null);
            RaiseStateChanged(RemoteMonitorState.Connected);
            timer.Change(1000, 1000);
        }

        internal void Enqueue(string text)
        {
            if (String.IsNullOrEmpty(text))
            {
                return;
            }

            bool overflowed = false;
            lock (bufferLock)
            {
                if (!active || disposed)
                {
                    return;
                }

                buffer.Append(text);
                int excessBytes = Encoding.UTF8.GetByteCount(buffer.ToString()) - MaximumQueueBytes;
                if (excessBytes > 0)
                {
                    int charactersToRemove = CharactersForByteLimit(buffer.ToString(), excessBytes);
                    buffer.Remove(0, charactersToRemove);
                    overflowed = true;
                }
            }

            if (overflowed)
            {
                Action handler = QueueOverflowed;
                if (handler != null)
                {
                    handler();
                }
            }
        }

        internal async Task StopAsync()
        {
            timer.Change(Timeout.Infinite, Timeout.Infinite);
            lock (bufferLock)
            {
                active = false;
            }

            await sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await SendBufferedDataAsync(true).ConfigureAwait(false);
            }
            finally
            {
                sendLock.Release();
                RaiseStateChanged(RemoteMonitorState.Stopped);
            }
        }

        private async void TimerTick(object state)
        {
            if (!await sendLock.WaitAsync(0).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                bool isActive;
                DateTime started;
                bool warn;
                lock (bufferLock)
                {
                    isActive = active;
                    started = sessionStartedUtc;
                    warn = isActive && !expirationWarningRaised &&
                        DateTime.UtcNow - started >= ExpirationWarningTime;
                    if (warn)
                    {
                        expirationWarningRaised = true;
                    }
                }

                if (!isActive)
                {
                    return;
                }

                if (warn)
                {
                    Action warningHandler = SessionExpiring;
                    if (warningHandler != null)
                    {
                        warningHandler();
                    }
                }

                await SendBufferedDataAsync(false).ConfigureAwait(false);

                if (DateTime.UtcNow - started >= SessionDuration)
                {
                    timer.Change(Timeout.Infinite, Timeout.Infinite);
                    lock (bufferLock)
                    {
                        active = false;
                    }
                    await SendBufferedDataAsync(true).ConfigureAwait(false);
                    RaiseStateChanged(RemoteMonitorState.Stopped);
                }
            }
            finally
            {
                sendLock.Release();
            }
        }

        private async Task SendBufferedDataAsync(bool finalAttempt)
        {
            while (true)
            {
                string chunk;
                lock (bufferLock)
                {
                    if (buffer.Length == 0)
                    {
                        return;
                    }

                    int length = CharactersForByteLimit(buffer.ToString(), MaximumMessageBytes);
                    chunk = buffer.ToString(0, length);
                    buffer.Remove(0, length);
                }

                try
                {
                    int chunkBytes = Encoding.UTF8.GetByteCount(chunk);
                    WriteDiagnostic("Próba wysłania " + chunkBytes + " bajtów.", false, null);
                    using (StringContent content = new StringContent(chunk, Encoding.UTF8, "text/plain"))
                    using (HttpResponseMessage response = await HttpClient.PostAsync(RemoteTopicUrl, content).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            string responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            if (responseBody.Length > 500)
                            {
                                responseBody = responseBody.Substring(0, 500) + "...";
                            }

                            throw new HttpRequestException(
                                "HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase +
                                (String.IsNullOrWhiteSpace(responseBody) ? String.Empty : ": " + responseBody));
                        }

                        WriteDiagnostic(
                            "Wysłano " + chunkBytes + " bajtów; serwer odpowiedział HTTP " +
                            (int)response.StatusCode + " " + response.ReasonPhrase + ".",
                            false,
                            null);
                    }
                    RaiseStateChanged(RemoteMonitorState.Connected);
                }
                catch (Exception ex)
                {
                    bool overflowed = false;
                    lock (bufferLock)
                    {
                        buffer.Insert(0, chunk);
                        int excessBytes = Encoding.UTF8.GetByteCount(buffer.ToString()) - MaximumQueueBytes;
                        if (excessBytes > 0)
                        {
                            buffer.Remove(0, CharactersForByteLimit(buffer.ToString(), excessBytes));
                            overflowed = true;
                        }
                    }
                    if (overflowed)
                    {
                        Action overflowHandler = QueueOverflowed;
                        if (overflowHandler != null)
                        {
                            overflowHandler();
                        }
                    }
                    WriteDiagnostic(
                        "Błąd wysyłania: " + GetExceptionMessage(ex),
                        true,
                        ex.ToString());
                    RaiseStateChanged(RemoteMonitorState.Retrying);
                    return;
                }

                if (!finalAttempt)
                {
                    // Wszystkie już oczekujące paczki są wysyłane kolejno w tym samym cyklu.
                    continue;
                }
            }
        }

        private static int CharactersForByteLimit(string text, int byteLimit)
        {
            int bytes = 0;
            int index = 0;
            while (index < text.Length)
            {
                int characterLength = Char.IsHighSurrogate(text[index]) && index + 1 < text.Length &&
                    Char.IsLowSurrogate(text[index + 1]) ? 2 : 1;
                int characterBytes = Encoding.UTF8.GetByteCount(text.Substring(index, characterLength));
                if (bytes + characterBytes > byteLimit)
                {
                    break;
                }
                bytes += characterBytes;
                index += characterLength;
            }
            return Math.Max(1, index);
        }

        private static HttpClient CreateHttpClient()
        {
            // Aplikacja jest kompilowana dla .NET Framework, który bez jawnego
            // ustawienia może próbować połączenia przy użyciu wyłączonego już TLS 1.0.
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            HttpClient client = new HttpClient();
            client.Timeout = TimeSpan.FromSeconds(8);
            return client;
        }

        private static string GetExceptionMessage(Exception exception)
        {
            StringBuilder message = new StringBuilder();
            Exception current = exception;
            while (current != null)
            {
                if (message.Length > 0)
                {
                    message.Append(" -> ");
                }
                message.Append(current.GetType().Name);
                message.Append(": ");
                message.Append(current.Message);
                current = current.InnerException;
            }
            return message.ToString();
        }

        private void WriteDiagnostic(string message, bool notify, string details)
        {
            string logEntry = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "] " + message;
            if (!String.IsNullOrWhiteSpace(details))
            {
                logEntry += Environment.NewLine + details;
            }

            try
            {
                lock (DiagnosticLogLock)
                {
                    string directory = Path.GetDirectoryName(DiagnosticLogPath);
                    Directory.CreateDirectory(directory);
                    File.AppendAllText(
                        DiagnosticLogPath,
                        logEntry + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch
            {
                // Diagnostyka nie może zatrzymać monitora portu szeregowego.
            }

            if (notify)
            {
                Action<string> handler = DiagnosticMessage;
                if (handler != null)
                {
                    handler(message);
                }
            }
        }

        private void RaiseStateChanged(RemoteMonitorState state)
        {
            Action<RemoteMonitorState> handler = StateChanged;
            if (handler != null)
            {
                handler(state);
            }
        }

        private void ThrowIfDisposed()
        {
            if (disposed)
            {
                throw new ObjectDisposedException("RemoteMonitorService");
            }
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            timer.Dispose();
            sendLock.Dispose();
        }
    }
}
