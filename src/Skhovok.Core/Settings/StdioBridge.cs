using System.IO.Pipes;
using System.Text;

namespace Skhovok.Core.Settings;

/// <summary>
/// stdin/stdout/stderr і код виходу між двома процесами, які не є батьком і дитиною: процес усередині чужого пакета
/// (<see cref="Serve"/>) передає свої потоки Сховку, запущеному зовні (<see cref="Client"/>). Іменовані канали — лише для
/// того самого користувача Windows, з випадковою назвою. Зник один бік — завершується й другий.
/// </summary>
public static class StdioBridge
{
    const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    /// <summary>
    /// Запустити другий процес (<paramref name="launch"/> отримує назву каналів) і передавати потоки до його кінця.
    /// Повертає його код виходу; null — за <paramref name="connect"/> він не під'єднався.
    /// </summary>
    public static int? Serve(Action<string> launch, Stream stdin, Stream stdout, Stream stderr, TimeSpan connect)
    {
        var name = "skhovok-" + Guid.NewGuid().ToString("N");
        using var input = Server(name + "-in", PipeDirection.Out);
        using var output = Server(name + "-out", PipeDirection.In);
        using var error = Server(name + "-err", PipeDirection.In);
        using var control = Server(name + "-ctl", PipeDirection.InOut);
        launch(name);
        using (var cts = new CancellationTokenSource(connect))
        {
            try { Task.WhenAll(new[] { input, output, error, control }.Select(p => p.WaitForConnectionAsync(cts.Token))).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { return null; }
        }

        // Читання stdin не скасувати, тому — фоновий потік: він не тримає процес живим після відповіді з кодом.
        new Thread(() =>
        {
            try { stdin.CopyTo(input); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // другий бік уже завершився: код прийде каналом ctl
            finally { input.Dispose(); } // кінець stdin — кінець і для другого процесу
        }) { IsBackground = true, Name = "stdin" }.Start();

        var pumps = Task.WhenAll(Pump(output, stdout), Pump(error, stderr));
        var code = new byte[4];
        try
        {
            if (control.ReadAtLeastAsync(code, 4, throwOnEndOfStream: false).AsTask().GetAwaiter().GetResult() < 4) return 1; // зник, не відзвітувавши
            pumps.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { return 1; }
        return BitConverter.ToInt32(code);

        async Task Pump(Stream from, Stream to)
        {
            try { await from.CopyToAsync(to).ConfigureAwait(false); }
            catch { control.Dispose(); throw; } // нікому писати (хост закрив stdout) — рвемо керівний канал, і другий процес завершиться
        }
    }

    static NamedPipeServerStream Server(string name, PipeDirection direction) => new(name, direction, 1, PipeTransmissionMode.Byte, Options);

    /// <summary>Бік процесу, запущеного зовні.</summary>
    public sealed class Client
    {
        readonly NamedPipeClientStream _control;
        int _finished;
        public Stream In { get; }
        public Stream Out { get; }
        public Stream Err { get; }

        /// <param name="hostGone">Викликається, якщо перший процес зник раніше за <see cref="Finish"/>.</param>
        public Client(string name, TimeSpan connect, Action hostGone)
        {
            In = Open(name + "-in", PipeDirection.In);
            Out = Open(name + "-out", PipeDirection.Out);
            Err = Open(name + "-err", PipeDirection.Out);
            _control = Open(name + "-ctl", PipeDirection.InOut);
            _ = Watch();

            NamedPipeClientStream Open(string n, PipeDirection d)
            {
                var p = new NamedPipeClientStream(".", n, d, Options);
                p.Connect(connect);
                return p;
            }
            async Task Watch()
            {
                try { await _control.ReadAsync(new byte[1]).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { } // канал закрито — те саме, що кінець
                if (Interlocked.Exchange(ref _finished, 1) == 0) hostGone();
            }
        }

        /// <summary>Усе виведено: закрити потоки й передати код виходу.</summary>
        public void Finish(int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) != 0) return;
            Out.Dispose();
            Err.Dispose();
            try { _control.Write(BitConverter.GetBytes(code)); }
            catch (IOException) { } // перший процес зник саме зараз — код уже нікому
            _control.Dispose();
            In.Dispose();
        }
    }

    /// <summary>Рядок аргументів, який CommandLineToArgvW розбере назад у ті самі: зворотні риски подвоюються лише перед лапками.</summary>
    public static string CommandLine(IEnumerable<string> args) => string.Join(' ', args.Select(Quote));

    static string Quote(string a)
    {
        if (a.Length > 0 && a.AsSpan().IndexOfAny(" \t\"") < 0) return a;
        var sb = new StringBuilder("\"");
        int slashes = 0;
        foreach (var c in a)
        {
            if (c == '\\') { slashes++; continue; }
            sb.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }
}
