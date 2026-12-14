using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

internal static class Program
{
    private static readonly SemaphoreSlim OutputLock = new(1, 1);
    private static readonly object StateLock = new();
    private static CancellationTokenSource? activeCancellation;
    private static Task? activeTask;

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseMiddleDown = 0x0020;
    private const uint MouseMiddleUp = 0x0040;
    private const uint KeyUp = 0x0002;
    private const uint KeyExtended = 0x0001;
    private const int VkEscape = 0x1B;

    private static async Task<int> Main()
    {
        Stream input = Console.OpenStandardInput();
        while (true)
        {
            byte[]? frame;
            try
            {
                frame = await ReadFrameAsync(input);
            }
            catch (Exception ex)
            {
                await WriteStatusAsync("ERROR", "No se pudo leer el mensaje de la extensión: " + ex.Message);
                break;
            }

            if (frame is null) break;

            try
            {
                using JsonDocument document = JsonDocument.Parse(frame);
                JsonElement root = document.RootElement;
                string command = root.TryGetProperty("type", out JsonElement typeElement)
                    ? typeElement.GetString() ?? ""
                    : "";

                if (command == "START")
                {
                    await StartSequenceAsync(root);
                }
                else if (command == "CANCEL")
                {
                    CancellationTokenSource? cancellation;
                    lock (StateLock) cancellation = activeCancellation;
                    cancellation?.Cancel();
                }
            }
            catch (Exception ex)
            {
                await WriteStatusAsync("ERROR", ex.Message);
            }
        }

        CancellationTokenSource? current;
        Task? task;
        lock (StateLock)
        {
            current = activeCancellation;
            task = activeTask;
        }
        current?.Cancel();
        if (task is not null)
        {
            try { await task; } catch { }
        }
        return 0;
    }

    private static async Task StartSequenceAsync(JsonElement root)
    {
        int count = root.GetProperty("count").GetInt32();
        if (count < 1 || count > 1_000_000) throw new InvalidOperationException("Cantidad de repeticiones inválida.");

        JsonElement actionsElement = root.GetProperty("actions");
        if (actionsElement.ValueKind != JsonValueKind.Array || actionsElement.GetArrayLength() == 0)
            throw new InvalidOperationException("El patrón no contiene acciones.");

        List<PatternAction> actions = new();
        foreach (JsonElement item in actionsElement.EnumerateArray())
        {
            string actionType = item.GetProperty("type").GetString() ?? "";
            string? key = item.TryGetProperty("key", out JsonElement keyValue) ? keyValue.GetString() : null;
            string? button = item.TryGetProperty("button", out JsonElement buttonValue) ? buttonValue.GetString() : null;
            int delayAfter = item.TryGetProperty("delayAfterMs", out JsonElement delayValue) ? delayValue.GetInt32() : 0;
            int duration = item.TryGetProperty("durationMs", out JsonElement durationValue) ? durationValue.GetInt32() : 0;
            if (delayAfter < 0 || duration < 0) throw new InvalidOperationException("El patrón tiene un tiempo negativo.");
            if (actionType == "key" && string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Hay una acción de teclado sin tecla.");
            if (actionType == "mouse" && string.IsNullOrWhiteSpace(button)) throw new InvalidOperationException("Hay una acción de mouse sin botón.");
            if (actionType != "key" && actionType != "mouse" && actionType != "wait")
                throw new InvalidOperationException("Tipo de acción no reconocido: " + actionType);
            actions.Add(new PatternAction(actionType, key, button, delayAfter, duration));
        }

        CancellationTokenSource cancellation = new();
        lock (StateLock)
        {
            if (activeCancellation is not null)
            {
                cancellation.Dispose();
                throw new InvalidOperationException("Ya hay una secuencia en ejecución.");
            }
            activeCancellation = cancellation;
            activeTask = Task.Run(() => ExecuteSequenceAsync(actions, count, cancellation));
        }
        await WriteStatusAsync("STARTED", "");
    }

    private static async Task ExecuteSequenceAsync(
        IReadOnlyList<PatternAction> actions,
        int count,
        CancellationTokenSource cancellation)
    {
        string finalStatus = "FINISHED";
        string finalMessage = "";

        // Escape se vigila en un hilo independiente. Así no hace falta dividir
        // cada espera en cientos de Task.Delay(5), lo que en Windows podía
        // convertir 1000 ms en aproximadamente 3-4 segundos por la resolución
        // del temporizador del sistema.
        Task escapeMonitor = Task.Factory.StartNew(
            () => MonitorEscape(cancellation),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        try
        {
            for (int repetition = 0; repetition < count; repetition++)
            {
                foreach (PatternAction action in actions)
                {
                    CheckCancellation(cancellation);
                    switch (action.Type)
                    {
                        case "mouse":
                            SendMouse(action.Button!);
                            break;
                        case "key":
                            SendKey(action.Key!);
                            break;
                        case "wait":
                            await DelayWithEscapeAsync(action.DurationMs, cancellation);
                            break;
                    }

                    if (action.DelayAfterMs > 0)
                        await DelayWithEscapeAsync(action.DelayAfterMs, cancellation);
                }
            }
        }
        catch (OperationCanceledException)
        {
            finalStatus = "CANCELLED";
        }
        catch (Exception ex)
        {
            finalStatus = "ERROR";
            finalMessage = ex.Message;
        }
        finally
        {
            // Detiene y espera al vigilante antes de liberar el token.
            try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
            try { await escapeMonitor; } catch { }

            lock (StateLock)
            {
                if (ReferenceEquals(activeCancellation, cancellation))
                {
                    activeCancellation = null;
                    activeTask = null;
                }
            }
            cancellation.Dispose();
            await WriteStatusAsync(finalStatus, finalMessage);
        }
    }

    private static void MonitorEscape(CancellationTokenSource cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            if (IsKeyPressed(VkEscape))
            {
                try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
                return;
            }

            // Esta pausa solo afecta la latencia de detección de ESC; no forma
            // parte de los tiempos de las acciones del patrón.
            Thread.Sleep(1);
        }
    }

    private static async Task DelayWithEscapeAsync(int milliseconds, CancellationTokenSource cancellation)
    {
        if (milliseconds <= 0) return;

        CheckCancellation(cancellation);
        // Una sola espera por acción, en lugar de cientos de esperas de 5 ms.
        // El monitor de ESC independiente mantiene la cancelación disponible.
        await Task.Delay(milliseconds, cancellation.Token);
        CheckCancellation(cancellation);
    }

    private static void CheckCancellation(CancellationTokenSource cancellation)
    {
        if (IsKeyPressed(VkEscape)) cancellation.Cancel();
        cancellation.Token.ThrowIfCancellationRequested();
    }

    private static bool IsKeyPressed(int virtualKey)
    {
        return (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
    }

    private static void SendMouse(string button)
    {
        // No se establecen coordenadas ni se envía MOUSEEVENTF_MOVE.
        // SendInput pulsa el botón en la posición física actual del puntero.
        (uint down, uint up) = button.ToLowerInvariant() switch
        {
            "right" => (MouseRightDown, MouseRightUp),
            "left" => (MouseLeftDown, MouseLeftUp),
            "middle" => (MouseMiddleDown, MouseMiddleUp),
            _ => throw new InvalidOperationException("Botón de mouse no admitido: " + button)
        };

        INPUT[] inputs =
        {
            new INPUT { Type = InputMouse, Data = new InputUnion { Mouse = new MOUSEINPUT { Flags = down } } },
            new INPUT { Type = InputMouse, Data = new InputUnion { Mouse = new MOUSEINPUT { Flags = up } } }
        };
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length) throw new InvalidOperationException("Windows no pudo enviar el clic del mouse.");
    }

    private static void SendKey(string key)
    {
        (ushort vk, bool extended) = GetVirtualKey(key);
        uint downFlags = extended ? KeyExtended : 0;
        uint upFlags = downFlags | KeyUp;
        INPUT[] inputs =
        {
            new INPUT { Type = InputKeyboard, Data = new InputUnion { Keyboard = new KEYBDINPUT { VirtualKey = vk, Flags = downFlags } } },
            new INPUT { Type = InputKeyboard, Data = new InputUnion { Keyboard = new KEYBDINPUT { VirtualKey = vk, Flags = upFlags } } }
        };
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length) throw new InvalidOperationException("Windows no pudo enviar la tecla " + key + ".");
    }

    private static (ushort VirtualKey, bool Extended) GetVirtualKey(string key)
    {
        return key switch
        {
            "ArrowDown" => (0x28, true),
            "ArrowUp" => (0x26, true),
            "ArrowLeft" => (0x25, true),
            "ArrowRight" => (0x27, true),
            "Enter" => (0x0D, false),
            "Escape" => (0x1B, false),
            "Tab" => (0x09, false),
            "Backspace" => (0x08, false),
            "Delete" => (0x2E, true),
            "Home" => (0x24, true),
            "End" => (0x23, true),
            "PageUp" => (0x21, true),
            "PageDown" => (0x22, true),
            " " => (0x20, false),
            _ when key.Length == 1 && char.IsLetter(key[0]) => ((ushort)char.ToUpperInvariant(key[0]), false),
            _ when key.Length == 1 && char.IsDigit(key[0]) => ((ushort)key[0], false),
            _ => throw new InvalidOperationException("Tecla no admitida: " + key)
        };
    }

    private static async Task<byte[]?> ReadFrameAsync(Stream input)
    {
        byte[] header = new byte[4];
        int headerRead = await ReadExactAsync(input, header, allowCleanEnd: true);
        if (headerRead == 0) return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > 1024 * 1024) throw new InvalidDataException("Tamaño de mensaje nativo inválido.");
        byte[] payload = new byte[length];
        await ReadExactAsync(input, payload, allowCleanEnd: false);
        return payload;
    }

    private static async Task<int> ReadExactAsync(Stream input, byte[] buffer, bool allowCleanEnd)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await input.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset));
            if (read == 0)
            {
                if (allowCleanEnd && offset == 0) return 0;
                throw new EndOfStreamException("El mensaje nativo llegó incompleto.");
            }
            offset += read;
        }
        return offset;
    }

    private static async Task WriteStatusAsync(string type, string message)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { type, message });
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, json.Length);

        await OutputLock.WaitAsync();
        try
        {
            Stream output = Console.OpenStandardOutput();
            await output.WriteAsync(header);
            await output.WriteAsync(json);
            await output.FlushAsync();
        }
        finally
        {
            OutputLock.Release();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint inputCount, INPUT[] inputs, int inputSize);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT Mouse;
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort VirtualKey;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    private sealed record PatternAction(string Type, string? Key, string? Button, int DelayAfterMs, int DurationMs);
}
