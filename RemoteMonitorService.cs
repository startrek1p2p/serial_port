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
        // Stały temat ntfy używany przez aplikację i stronę podglądu; dostęp nie wymaga logowania.
        internal const string RemoteTopicUrl = "https://ntfy.sh/kotl-serial-069tjbkhj57qsrf3co24sxg08xyglhcq";

        private const int MaximumMessageBytes = 4096;
        private const int MaximumQueueBytes = 256 * 1024;
        private const int RateLimitBurst = 60;
        private const int TimerIntervalMilliseconds = 250;
        private static readonly object DiagnosticLogLock = new object();
        private static readonly TimeSpan MaximumBatchDelay = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan RateLimitReplenishment = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan SessionDuration = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan ExpirationWarningTime = TimeSpan.FromMinutes(25);
        private static readonly HttpClient HttpClient = CreateHttpClient();

        private readonly object bufferLock = new object();
        private readonly StringBuilder buffer = new StringBuilder();
        private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource lifetimeCancellation = new CancellationTokenSource();
        private readonly Timer timer;
        private bool active;
        private bool disposed;
        private bool expirationWarningRaised;
        private bool overflowWarningRaised;
        private int bufferByteCount;
        private int consecutiveFailures;
        private double requestTokens = RateLimitBurst;
        private DateTime bufferStartedUtc;
        private DateTime rateLimitUpdatedUtc = DateTime.UtcNow;
        private DateTime retryNotBeforeUtc = DateTime.MinValue;
        private DateTime serverRetryNotBeforeUtc = DateTime.MinValue;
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
            bool serverBackoffActive;
            bool sessionCanStart;
            TimeSpan serverWaitTime;
            lock (bufferLock)
            {
                ThrowIfDisposed();
                DateTime now = DateTime.UtcNow;
                buffer.Clear();
                bufferByteCount = 0;
                bufferStartedUtc = DateTime.MinValue;
                consecutiveFailures = 0;
                retryNotBeforeUtc = DateTime.MinValue;
                expirationWarningRaised = false;
                overflowWarningRaised = false;
                sessionStartedUtc = now;
                serverWaitTime = serverRetryNotBeforeUtc > now
                    ? serverRetryNotBeforeUtc - now
                    : TimeSpan.Zero;
                serverBackoffActive = serverWaitTime > TimeSpan.Zero;
                sessionCanStart = serverWaitTime < SessionDuration;
                active = sessionCanStart;
            }

            if (!sessionCanStart)
            {
                WriteDiagnostic(
                    "Serwer nadal ogranicza wysyłanie. Spróbuj ponownie za około " +
                    Math.Ceiling(serverWaitTime.TotalMinutes) + " min.",
                    true,
                    null);
                RaiseStateChanged(RemoteMonitorState.Stopped);
                return;
            }

            WriteDiagnostic("Rozpoczęto sesję zdalnego podglądu.", false, null);
            RaiseStateChanged(serverBackoffActive
                ? RemoteMonitorState.Retrying
                : RemoteMonitorState.Connected);
            timer.Change(TimerIntervalMilliseconds, TimerIntervalMilliseconds);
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

                if (buffer.Length == 0)
                {
                    bufferStartedUtc = DateTime.UtcNow;
                }
                buffer.Append(text);
                bufferByteCount += Encoding.UTF8.GetByteCount(text);
                if (TrimBufferToLimitLocked() && !overflowWarningRaised)
                {
                    overflowWarningRaised = true;
                    overflowed = true;
                }
            }

            if (overflowed)
            {
                RaiseQueueOverflowed();
            }
        }

        internal Task StopAsync()
        {
            return StopAsync(CancellationToken.None);
        }

        internal async Task StopAsync(CancellationToken cancellationToken)
        {
            lock (bufferLock)
            {
                ThrowIfDisposed();
                active = false;
            }

            timer.Change(Timeout.Infinite, Timeout.Infinite);
            bool lockTaken = false;
            try
            {
                await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                lockTaken = true;
                await SendBufferedDataAsync(true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (lockTaken)
                {
                    sendLock.Release();
                }
                RaiseStateChanged(RemoteMonitorState.Stopped);
            }
        }

        private async void TimerTick(object state)
        {
            bool lockTaken = false;
            try
            {
                if (!await sendLock.WaitAsync(0, lifetimeCancellation.Token).ConfigureAwait(false))
                {
                    return;
                }
                lockTaken = true;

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
                        try
                        {
                            warningHandler();
                        }
                        catch (Exception ex)
                        {
                            WriteDiagnostic(
                                "Błąd obsługi ostrzeżenia o końcu sesji: " + ex.Message,
                                false,
                                ex.ToString());
                        }
                    }
                }

                if (DateTime.UtcNow - started >= SessionDuration)
                {
                    timer.Change(Timeout.Infinite, Timeout.Infinite);
                    lock (bufferLock)
                    {
                        active = false;
                    }
                    await SendBufferedDataAsync(true, lifetimeCancellation.Token).ConfigureAwait(false);
                    RaiseStateChanged(RemoteMonitorState.Stopped);
                }
                else
                {
                    await SendBufferedDataAsync(false, lifetimeCancellation.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Zamykanie usługi przerywa oczekujący callback timera.
            }
            catch (ObjectDisposedException)
            {
                // Dispose może zakończyć timer tuż przed rozpoczęciem callbacku.
            }
            catch (Exception ex)
            {
                WriteDiagnostic(
                    "Błąd callbacku zdalnego podglądu: " + GetExceptionMessage(ex),
                    false,
                    ex.ToString());
            }
            finally
            {
                if (lockTaken)
                {
                    sendLock.Release();
                }
            }
        }

        private async Task SendBufferedDataAsync(bool finalAttempt, CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string chunk;
                int chunkBytes;
                DateTime chunkStartedUtc;
                TimeSpan waitTime;
                lock (bufferLock)
                {
                    if (buffer.Length == 0)
                    {
                        bufferByteCount = 0;
                        bufferStartedUtc = DateTime.MinValue;
                        return;
                    }

                    DateTime now = DateTime.UtcNow;
                    bool fullMessageReady = bufferByteCount >= MaximumMessageBytes;
                    bool batchExpired = bufferStartedUtc != DateTime.MinValue &&
                        now - bufferStartedUtc >= MaximumBatchDelay;
                    if (!finalAttempt && !fullMessageReady && !batchExpired)
                    {
                        return;
                    }

                    waitTime = GetSendDelayLocked(now);
                    if (waitTime > TimeSpan.Zero)
                    {
                        chunk = null;
                        chunkBytes = 0;
                        chunkStartedUtc = DateTime.MinValue;
                    }
                    else
                    {
                        ConsumeRequestTokenLocked(now);
                        int length = CharactersWithinByteLimit(buffer, MaximumMessageBytes);
                        chunk = buffer.ToString(0, length);
                        chunkBytes = Utf8ByteCount(buffer, 0, length);
                        chunkStartedUtc = bufferStartedUtc;
                        buffer.Remove(0, length);
                        bufferByteCount -= chunkBytes;
                        if (buffer.Length == 0)
                        {
                            bufferByteCount = 0;
                            bufferStartedUtc = DateTime.MinValue;
                        }
                    }
                }

                if (waitTime > TimeSpan.Zero)
                {
                    if (!finalAttempt)
                    {
                        return;
                    }
                    await Task.Delay(waitTime, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                TimeSpan? serverBackoff = null;
                try
                {
                    WriteDiagnostic("Próba wysłania " + chunkBytes + " bajtów.", false, null);
                    using (StringContent content = new StringContent(chunk, Encoding.UTF8, "text/plain"))
                    using (HttpResponseMessage response = await HttpClient.PostAsync(
                        RemoteTopicUrl,
                        content,
                        cancellationToken).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            if ((int)response.StatusCode == 429)
                            {
                                serverBackoff = GetRetryDelay(response);
                            }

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
                    lock (bufferLock)
                    {
                        consecutiveFailures = 0;
                        retryNotBeforeUtc = DateTime.MinValue;
                        serverRetryNotBeforeUtc = DateTime.MinValue;
                    }
                    RaiseStateChanged(RemoteMonitorState.Connected);
                }
                catch (OperationCanceledException)
                {
                    RestoreChunk(chunk, chunkBytes, chunkStartedUtc);
                    throw;
                }
                catch (Exception ex)
                {
                    RestoreChunk(chunk, chunkBytes, chunkStartedUtc);
                    bool sessionEndedForBackoff;
                    TimeSpan retryDelay = ApplyFailureBackoff(
                        serverBackoff,
                        out sessionEndedForBackoff);
                    if (sessionEndedForBackoff)
                    {
                        timer.Change(Timeout.Infinite, Timeout.Infinite);
                        WriteDiagnostic(
                            "Serwer wymaga oczekiwania dłuższego niż pozostały czas sesji. " +
                            "Zdalny podgląd został zakończony.",
                            true,
                            ex.ToString());
                        RaiseStateChanged(RemoteMonitorState.Stopped);
                        return;
                    }
                    WriteDiagnostic(
                        "Błąd wysyłania; kolejna próba najwcześniej za " +
                        Math.Ceiling(retryDelay.TotalSeconds) + " s: " + GetExceptionMessage(ex),
                        true,
                        ex.ToString());
                    RaiseStateChanged(RemoteMonitorState.Retrying);
                    return;
                }

                if (!finalAttempt)
                {
                    // Zwykły cykl timera wysyła najwyżej jedną paczkę.
                    return;
                }

                continue;
            }
        }

        private TimeSpan GetSendDelayLocked(DateTime now)
        {
            DateTime nextRetryUtc = retryNotBeforeUtc > serverRetryNotBeforeUtc
                ? retryNotBeforeUtc
                : serverRetryNotBeforeUtc;
            if (nextRetryUtc > now)
            {
                return nextRetryUtc - now;
            }

            RefillRequestTokensLocked(now);
            if (requestTokens >= 1D)
            {
                return TimeSpan.Zero;
            }

            double missingTokens = 1D - requestTokens;
            return TimeSpan.FromTicks((long)Math.Ceiling(
                RateLimitReplenishment.Ticks * missingTokens));
        }

        private void ConsumeRequestTokenLocked(DateTime now)
        {
            RefillRequestTokensLocked(now);
            requestTokens = Math.Max(0D, requestTokens - 1D);
        }

        private void RefillRequestTokensLocked(DateTime now)
        {
            if (now <= rateLimitUpdatedUtc)
            {
                return;
            }

            requestTokens = Math.Min(
                RateLimitBurst,
                requestTokens + (now - rateLimitUpdatedUtc).TotalMilliseconds /
                    RateLimitReplenishment.TotalMilliseconds);
            rateLimitUpdatedUtc = now;
        }

        private TimeSpan ApplyFailureBackoff(
            TimeSpan? serverBackoff,
            out bool sessionEndedForBackoff)
        {
            lock (bufferLock)
            {
                DateTime now = DateTime.UtcNow;
                sessionEndedForBackoff = false;
                TimeSpan delay;
                if (serverBackoff.HasValue)
                {
                    delay = serverBackoff.Value;
                    requestTokens = 0D;
                    rateLimitUpdatedUtc = now;
                    consecutiveFailures = 0;
                    retryNotBeforeUtc = DateTime.MinValue;
                }
                else
                {
                    consecutiveFailures++;
                    double seconds = Math.Min(
                        MaximumRetryDelay.TotalSeconds,
                        Math.Pow(2D, Math.Min(consecutiveFailures, 5)));
                    delay = TimeSpan.FromSeconds(seconds);
                }

                if (delay < TimeSpan.FromSeconds(1))
                {
                    delay = TimeSpan.FromSeconds(1);
                }

                if (serverBackoff.HasValue)
                {
                    serverRetryNotBeforeUtc = AddDelayWithoutOverflow(now, delay);
                    TimeSpan remainingSessionTime = SessionDuration - (now - sessionStartedUtc);
                    if (active &&
                        (remainingSessionTime <= TimeSpan.Zero || delay >= remainingSessionTime))
                    {
                        active = false;
                        sessionEndedForBackoff = true;
                    }
                }
                else
                {
                    retryNotBeforeUtc = AddDelayWithoutOverflow(now, delay);
                }
                return delay;
            }
        }

        private static DateTime AddDelayWithoutOverflow(DateTime value, TimeSpan delay)
        {
            TimeSpan maximumDelay = DateTime.MaxValue - value;
            return delay >= maximumDelay ? DateTime.MaxValue : value + delay;
        }

        private static TimeSpan GetRetryDelay(HttpResponseMessage response)
        {
            if (response.Headers.RetryAfter != null)
            {
                if (response.Headers.RetryAfter.Delta.HasValue)
                {
                    return response.Headers.RetryAfter.Delta.Value;
                }
                if (response.Headers.RetryAfter.Date.HasValue)
                {
                    TimeSpan delay = response.Headers.RetryAfter.Date.Value.UtcDateTime - DateTime.UtcNow;
                    if (delay > TimeSpan.Zero)
                    {
                        return delay;
                    }
                }
            }
            return RateLimitReplenishment;
        }

        private void RestoreChunk(string chunk, int chunkBytes, DateTime chunkStartedUtc)
        {
            bool overflowed;
            lock (bufferLock)
            {
                buffer.Insert(0, chunk);
                bufferByteCount += chunkBytes;
                if (bufferStartedUtc == DateTime.MinValue ||
                    (chunkStartedUtc != DateTime.MinValue && chunkStartedUtc < bufferStartedUtc))
                {
                    bufferStartedUtc = chunkStartedUtc;
                }
                overflowed = TrimBufferToLimitLocked() && !overflowWarningRaised;
                if (overflowed)
                {
                    overflowWarningRaised = true;
                }
            }
            if (overflowed)
            {
                RaiseQueueOverflowed();
            }
        }

        private bool TrimBufferToLimitLocked()
        {
            int excessBytes = bufferByteCount - MaximumQueueBytes;
            if (excessBytes <= 0)
            {
                return false;
            }

            int charactersToRemove = CharactersToRemoveForBytes(buffer, excessBytes);
            int removedBytes = Utf8ByteCount(buffer, 0, charactersToRemove);
            buffer.Remove(0, charactersToRemove);
            bufferByteCount -= removedBytes;
            if (buffer.Length == 0)
            {
                bufferByteCount = 0;
                bufferStartedUtc = DateTime.MinValue;
            }
            return true;
        }

        private static int CharactersWithinByteLimit(StringBuilder text, int byteLimit)
        {
            int bytes = 0;
            int index = 0;
            while (index < text.Length)
            {
                int characterLength;
                int characterBytes = Utf8CharacterBytes(text, index, out characterLength);
                if (bytes + characterBytes > byteLimit)
                {
                    break;
                }
                bytes += characterBytes;
                index += characterLength;
            }
            return index;
        }

        private static int CharactersToRemoveForBytes(StringBuilder text, int bytesToRemove)
        {
            int bytes = 0;
            int index = 0;
            while (index < text.Length && bytes < bytesToRemove)
            {
                int characterLength;
                bytes += Utf8CharacterBytes(text, index, out characterLength);
                index += characterLength;
            }
            return index;
        }

        private static int Utf8ByteCount(StringBuilder text, int startIndex, int characterCount)
        {
            int bytes = 0;
            int endIndex = startIndex + characterCount;
            int index = startIndex;
            while (index < endIndex)
            {
                int characterLength;
                bytes += Utf8CharacterBytes(text, index, out characterLength);
                index += characterLength;
            }
            return bytes;
        }

        private static int Utf8CharacterBytes(StringBuilder text, int index, out int characterLength)
        {
            char character = text[index];
            if (Char.IsHighSurrogate(character) && index + 1 < text.Length &&
                Char.IsLowSurrogate(text[index + 1]))
            {
                characterLength = 2;
                return 4;
            }

            characterLength = 1;
            if (character <= 0x7F)
            {
                return 1;
            }
            if (character <= 0x7FF)
            {
                return 2;
            }
            return 3;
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
                    try
                    {
                        handler(message);
                    }
                    catch
                    {
                        // Handler diagnostyki nie może przerwać mechanizmu ponawiania.
                    }
                }
            }
        }

        private void RaiseStateChanged(RemoteMonitorState state)
        {
            Action<RemoteMonitorState> handler = StateChanged;
            if (handler != null)
            {
                try
                {
                    handler(state);
                }
                catch (Exception ex)
                {
                    WriteDiagnostic("Błąd obsługi zmiany stanu: " + ex.Message, false, ex.ToString());
                }
            }
        }

        private void RaiseQueueOverflowed()
        {
            Action handler = QueueOverflowed;
            if (handler != null)
            {
                try
                {
                    handler();
                }
                catch (Exception ex)
                {
                    WriteDiagnostic("Błąd obsługi przepełnienia kolejki: " + ex.Message, false, ex.ToString());
                }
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
            lock (bufferLock)
            {
                if (disposed)
                {
                    return;
                }
                disposed = true;
                active = false;
            }

            lifetimeCancellation.Cancel();
            using (ManualResetEvent callbacksFinished = new ManualResetEvent(false))
            {
                if (timer.Dispose(callbacksFinished))
                {
                    callbacksFinished.WaitOne();
                }
            }
            sendLock.Dispose();
            lifetimeCancellation.Dispose();
        }
    }
}
