using System.Threading.Channels;
using Renci.SshNet;

namespace PocketAdmin;

public sealed class TerminalViewModel(ISshService ssh)
{
    private Session? current;

    public string Status { get; private set; } = UiText.Get("Откройте терминал после подключения SSH.");
    public bool IsOpen => current is not null;
    public event Action? Changed;

    public async Task RunAsync(uint columns, uint rows, Func<byte[], Task> render)
    {
        if (current is not null || !AppSecurity.CanInteract)
            return;
        if (!ssh.IsConnected)
        {
            SetStatus(UiText.Get("Сначала подключитесь к серверу на вкладке «Обзор»."));
            return;
        }

        var session = new Session();
        current = session;
        SetStatus(UiText.Get("Открываем терминал…"));
        ShellStream? stream = null;
        Task? writer = null;
        Task? connectionWatch = null;
        Func<bool> connected = () => ssh.IsConnected;
        try
        {
            var channel = await ssh.OpenTerminalAsync(columns, rows);
            connected = channel.IsConnected;
            stream = channel.Stream;
            session.Stream = stream;
            if (session.Stop.IsCancellationRequested)
            {
                SetStatus(UiText.Get("Терминал закрыт."));
                return;
            }

            SetStatus(UiText.Get("Терминал подключён"));
            var shell = stream;
            connectionWatch = Task.Run(async () =>
            {
                // При локальном отключении SSH.NET может не разбудить ожидающий Read.
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
                while (await timer.WaitForNextTickAsync(session.Stop.Token))
                {
                    if (channel.IsConnected())
                        continue;
                    session.CloseStream();
                    break;
                }
            });
            // Блокирующие операции ShellStream выполняются вне потока интерфейса.
            writer = Task.Run(async () =>
            {
                try
                {
                    await foreach (var operation in session.Input.Reader.ReadAllAsync(session.Stop.Token))
                        if (AppSecurity.CanInteract) operation(shell);
                }
                catch (Exception) when (!session.Stop.IsCancellationRequested)
                {
                    session.Stop.Cancel();
                    session.CloseStream();
                    throw;
                }
            });

            var buffer = new byte[16384];
            while (!session.Stop.IsCancellationRequested)
            {
                int count = await Task.Run(() => shell.Read(buffer, 0, buffer.Length));
                if (count == 0 || session.Stop.IsCancellationRequested)
                    break;
                // Передаём байты: декодер терминала сохраняет неполные UTF-8 последовательности.
                await render(buffer[..count]);
            }
            SetStatus(connected() ? UiText.Get("Терминал закрыт.") : UiText.Get("SSH-соединение потеряно."));
        }
        catch (Exception)
        {
            SetStatus(session.Stop.IsCancellationRequested ? UiText.Get("Терминал закрыт.") :
                connected() ? UiText.Get("Ошибка канала терминала.") : UiText.Get("SSH-соединение потеряно."));
        }
        finally
        {
            session.Stop.Cancel();
            session.Input.Writer.TryComplete();
            if (stream is not null)
            {
                try { await Task.Run(session.CloseStream); }
                catch (Exception) { }
            }
            if (writer is not null)
            {
                try { await writer; }
                catch (OperationCanceledException) { }
                catch (Exception)
                {
                    SetStatus(connected() ? UiText.Get("Ошибка отправки данных терминала.") : UiText.Get("SSH-соединение потеряно."));
                }
            }
            if (connectionWatch is not null)
            {
                try { await connectionWatch; }
                catch (OperationCanceledException) { }
                catch (Exception) { SetStatus(UiText.Get("SSH-соединение потеряно.")); }
            }
            session.Stop.Dispose();
            current = null;
            Changed?.Invoke();
        }
    }

    public void Send(byte[] bytes)
    {
        if (AppSecurity.CanInteract && current?.Stream is not null)
        {
            Enqueue(shell =>
            {
                shell.Write(bytes, 0, bytes.Length);
                // ShellStream буферизует массивы байтов, а нажатия должны уходить сразу.
                shell.Flush();
            });
        }
    }

    public void Resize(uint columns, uint rows) =>
        Enqueue(shell => shell.ChangeWindowSize(columns, rows, 0, 0));

    public void Close()
    {
        var session = current;
        if (session is null)
            return;
        SetStatus(UiText.Get("Терминал закрывается…"));
        session.Stop.Cancel();
        // Read разблокируется при закрытии канала.
        if (session.Stream is not null)
            _ = Task.Run(() => { try { session.CloseStream(); } catch (Exception) { } });
    }

    private void Enqueue(Action<ShellStream> operation)
    {
        if (current is { } session && !session.Stop.IsCancellationRequested && !session.Input.Writer.TryWrite(operation))
            Close();
    }

    private void SetStatus(string value)
    {
        Status = value;
        Changed?.Invoke();
    }

    private sealed class Session
    {
        private int streamClosed;
        public ShellStream? Stream { get; set; }
        public CancellationTokenSource Stop { get; } = new();
        public Channel<Action<ShellStream>> Input { get; } = Channel.CreateBounded<Action<ShellStream>>(256);

        public void CloseStream()
        {
            if (Interlocked.Exchange(ref streamClosed, 1) == 0)
                Stream?.Dispose();
        }
    }
}
