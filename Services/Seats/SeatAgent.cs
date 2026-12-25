using NAudio.CoreAudioApi;
using NAudio.Wave;
using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services.Blocking;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace OpenStreamMS.Services.Seats;

/// <summary>
/// Agente de sesión: corre dentro de la sesión de Windows asignada al puesto
/// (lanzado como <c>OpenStreamMS.exe --seat-agent &lt;pipeName&gt;</c>).
/// Captura la pantalla vía DDA (o, si DDA no funciona en una sesión de RemoteIdd, del propio
/// driver) a un anillo de 3 texturas compartidas NT,
/// el audio vía WASAPI loopback, el cursor, e inyecta la entrada con SendInput.
/// </summary>
public static class SeatAgent
{
    private static volatile bool _stopping;
    private static int _inputsReceived;

    // ── Cursor por vía rápida ──
    // La posición sale de GetCursorPos en un hilo propio (CursorPoller) en cuanto cambia, sin
    // esperar a que DWM componga y DDA entregue el fotograma: DDA solo dice si se ve y su forma.
    private static volatile bool _ddaVisible = true;
    /// <summary>La imagen sale de RemoteIdd: el cursor ya viene en ella y el presentador no pinta el suyo.</summary>
    private static volatile bool _riddMode;
    private static readonly AutoResetEvent _cursorKick = new(false);
    /// <summary>QPC del movimiento inyectado más antiguo que aún no se ha visto en el cursor (0 = ninguno).</summary>
    private static long _pendingMoveQpc;
    /// <summary>Última vez (TickCount64) que GetCursorPos funcionó; si no, el cursor vuelve a salir de DDA.</summary>
    private static long _pollerOkTick;
    private static bool PollerHealthy => Environment.TickCount64 - Volatile.Read(ref _pollerOkTick) < 250;

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDpiAwarenessContext();
    [DllImport("user32.dll")] private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr dpiContext);
    private static readonly IntPtr PerMonitorAwareV2 = new(-4);   // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
    private static int _duplicate1Logged;

    /// <param name="outputName">Salida a capturar (<c>\\.\DISPLAYn</c>); null = la primera del escritorio
    /// (la única que tiene una sesión RDP). La mitad de la consola captura su pantalla virtual.</param>
    /// <param name="audio">false en la consola: su audio ya suena en local.</param>
    /// <param name="exclusive">Puesto exclusivo: Sunshine está en pausa y, si la imagen sale de
    /// RemoteIdd, el agente puede esperar el aviso del driver en vez de mirar el slot cada milisegundo.</param>
    public static int Run(string pipeName, string? outputName = null, bool audio = true, bool exclusive = false)
    {
        Logger.Log($"[SeatAgent] Iniciando agente en sesión {Process.GetCurrentProcess().SessionId} (pid={Environment.ProcessId})");
        // Antes de medir nada: sin esto, con la sesión escalada Windows da la pantalla y el cursor en
        // píxeles virtuales (4K al 200 % = 1920x1080), pero los fotogramas llegan en píxeles reales.
        // CopyResource entre tamaños distintos no copia nada: puesto en negro con el cursor (#154).
        // Falla con acceso denegado si ya estaba declarada (marca de compatibilidad HIGHDPIAWARE del
        // exe): solo importa si el proceso se queda de verdad sin conciencia (0).
        if (!SetProcessDpiAwarenessContext(PerMonitorAwareV2))
        {
            int error = Marshal.GetLastWin32Error();
            int awareness = GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext());
            if (awareness <= 0)
                Logger.Warning($"[SeatAgent] No se pudo declarar la conciencia de PPP ({error}): con la sesión escalada el puesto puede verse en negro.");
            else
                Logger.Log($"[SeatAgent] La conciencia de PPP ya estaba fijada fuera del programa ({awareness}).");
        }
        SeatChannel channel;
        try
        {
            channel = SeatPipes.Connect(pipeName, timeoutMs: 15000);
        }
        catch (Exception ex)
        {
            Logger.Error($"[SeatAgent] No se pudo conectar a la tubería '{pipeName}': {ex.Message}");
            return 1;
        }

        using (channel)
        {
            // Vigilante de apps bloqueadas solo en este puesto (la consola no se toca).
            StartBlockWatcher();

            // 1. Enumerar adaptadores y salidas para encontrar la pantalla de la sesión
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
            IDXGIAdapter1? adapter = null;
            IDXGIOutput? output = null;

            for (int attempt = 0; attempt < 20 && output is null; attempt++)
            {
                for (uint i = 0; factory.EnumAdapters1(i, out var ad).Success; i++)
                {
                    for (uint j = 0; ad.EnumOutputs(j, out var o).Success; j++)
                    {
                        var d = o.Description;
                        if (d.AttachedToDesktop &&
                            (outputName is null || string.Equals(d.DeviceName, outputName, StringComparison.OrdinalIgnoreCase)))
                        {
                            adapter = ad;
                            output = o;
                            break;
                        }
                    }
                    if (output is not null) break;
                }
                if (output is null) Thread.Sleep(500);
            }

            if (adapter is null || output is null)
            {
                Logger.Error(outputName is null
                    ? "[SeatAgent] No se encontró ninguna salida vinculada al escritorio de la sesión."
                    : $"[SeatAgent] No se encontró la salida {outputName}.");
                return 1;
            }

            var od = output.Description;
            int ow = od.DesktopCoordinates.Right - od.DesktopCoordinates.Left;
            int oh = od.DesktopCoordinates.Bottom - od.DesktopCoordinates.Top;
            var luid = adapter.Description1.Luid;
            Logger.Log($"[SeatAgent] Salida detectada: {od.DeviceName} ({ow}x{oh}) en {adapter.Description1.Description}");

            // 2. Crear dispositivo D3D11 y DDA
            D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device? dev, out ID3D11DeviceContext? ctx).CheckError();

            using var o1 = output.QueryInterface<IDXGIOutput1>();
            // Como en Recapture: la duplicación es del escritorio del hilo, y con la sesión bloqueada
            // (o en el UAC) el de entrada es Winlogon. Desde Default daba E_ACCESSDENIED al
            // reiniciar un puesto con la sesión bloqueada (#101). Unos segundos de margen por si
            // el escritorio está cambiando justo ahora.
            // En Windows 10, DuplicateOutput da E_UNEXPECTED en una sesión RDP reconectada (el puesto
            // reconecta para el micrófono o la resolución) y no vuelve hasta cerrar la sesión. Si la
            // sesión va por RemoteIdd, la imagen se lee entonces del driver, como hace Sunshine.
            bool riddFallback = outputName is null;   // la mitad de la consola no tiene RemoteIdd
            IDXGIOutputDuplication? dupl = null;
            RemoteIddFrames? ridd = null;
            for (int attempt = 0; dupl is null && ridd is null; attempt++)
            {
                string desktop = Injector.AttachThreadToInputDesktop();
                try
                {
                    dupl = Duplicate(o1, dev!);
                    Logger.Log($"[SeatAgent] Captura en el escritorio '{desktop}'.");
                }
                catch (Exception ex)
                {
                    if (riddFallback && GiveUpOnDuplication(ex, attempt + 1) && OpenRemoteIdd(dev!) is { } r)
                    {
                        ridd = r;
                        Logger.Log($"[SeatAgent] DuplicateOutput falló en el escritorio '{desktop}' ({ShortError(ex)}): " +
                                   $"la imagen se lee de RemoteIdd (sesión {r.SessionId}).");
                    }
                    else if (attempt >= 20)
                    {
                        Logger.Error($"[SeatAgent] DuplicateOutput falló en el escritorio '{desktop}': {ex.Message}");
                        return 1;
                    }
                    else Thread.Sleep(250);
                }
            }

            // 3. Crear el anillo de 3 texturas D3D11 compartidas
            const int RingSize = 3;
            var sharedTextures = new ID3D11Texture2D[RingSize];
            var keyedMutexes = new IDXGIKeyedMutex[RingSize];
            var handles = new long[RingSize];

            var texDesc = new Texture2DDescription
            {
                Width = (uint)ow,
                Height = (uint)oh,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                MiscFlags = ResourceOptionFlags.SharedNTHandle | ResourceOptionFlags.SharedKeyedMutex
            };

            for (int i = 0; i < RingSize; i++)
            {
                sharedTextures[i] = dev!.CreateTexture2D(texDesc);
                keyedMutexes[i] = sharedTextures[i].QueryInterface<IDXGIKeyedMutex>();
                using var r1 = sharedTextures[i].QueryInterface<IDXGIResource1>();
                IntPtr h = r1.CreateSharedHandle(null, unchecked((Vortice.DXGI.SharedResourceFlags)(int)0x80000001 /*GENERIC_ALL*/), null);
                handles[i] = h.ToInt64();
            }

            Logger.Log($"[SeatAgent] Anillo de {RingSize} texturas compartidas creado ({ow}x{oh}).");

            // 4. Anunciar las texturas al servicio
            var initObj = new JsonObject
            {
                ["op"] = "textures",
                ["pid"] = Environment.ProcessId,
                ["width"] = ow,
                ["height"] = oh,
                ["luidLow"] = luid.LowPart,
                ["luidHigh"] = luid.HighPart,
                ["handles"] = new JsonArray(handles.Select(h => (JsonNode)h).ToArray())
            };
            channel.SendJson(initObj);

            // 5. Iniciar audio loopback
            using var audioCapture = audio ? StartAudio(channel) : null;

            // 6. Iniciar hilo de captura de pantalla y cursor
            string gdi = od.DeviceName;
            var captureThread = new Thread(() => CaptureLoop(channel, dev!, ctx!, o1, gdi, dupl, ridd, riddFallback, exclusive,
                                                             sharedTextures, keyedMutexes))
            {
                IsBackground = true,
                Name = "SeatAgent_Capture",
                Priority = ThreadPriority.Highest,
            };
            captureThread.Start();
            TryRaiseGpuPriority(dev!, "agente");

            // 6b. Cursor por vía rápida (coordenadas de la salida capturada, como las de DDA)
            int offX = od.DesktopCoordinates.Left, offY = od.DesktopCoordinates.Top;
            new Thread(() => CursorPoller(channel, offX, offY))
            {
                IsBackground = true,
                Name = "SeatAgent_Cursor",
                Priority = ThreadPriority.Highest,
            }.Start();

            // 7. Bucle de inyección de entrada (hilo principal)
            var injector = new Injector();
            injector.EnsureInputDesktop();
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
            var injectLatency = new SeatLatency("lectura→inyección");
            long nextInjectStats = Environment.TickCount64 + 10_000;

            while (!_stopping)
            {
                var msg = channel.Receive();
                if (msg is null) break; // Tubería cerrada

                var (type, data) = msg.Value;
                switch (type)
                {
                    case SeatMsg.Input:
                        if (data.Length >= SeatInputEvent.Size)
                        {
                            var ev = MemoryMarshal.Read<SeatInputEvent>(data);
                            if (Interlocked.Increment(ref _inputsReceived) <= 3)
                                // Del teclado, nunca la tecla: podría ser la contraseña (#101).
                                Logger.Log(ev.Kind == SeatInputEvent.Keyboard
                                    ? $"[SeatAgent] Entrada recibida: teclado"
                                    : $"[SeatAgent] Entrada recibida: tipo={ev.Kind} flags={ev.Flags:X} dx={ev.Dx} dy={ev.Dy} código={ev.Code:X}");
                            injector.Inject(ev);
                            injectLatency.AddSince(ev.Qpc);
                            if (ev.Kind == SeatInputEvent.Mouse && (ev.Dx != 0 || ev.Dy != 0))
                            {
                                Interlocked.CompareExchange(ref _pendingMoveQpc, ev.Qpc, 0);
                                _cursorKick.Set();
                            }
                            if (Environment.TickCount64 >= nextInjectStats)
                            {
                                nextInjectStats = Environment.TickCount64 + 10_000;
                                if (injectLatency.Flush() is { Length: > 0 } st) Logger.Log($"[SeatAgent] 10 s:{st}");
                            }
                        }
                        else Logger.Warning($"[SeatAgent] Mensaje de entrada de {data.Length} bytes (se esperaban {SeatInputEvent.Size}).");
                        break;

                    case SeatMsg.Json:
                        try
                        {
                            var json = SeatChannel.ParseJson(data);
                            if (json["op"]?.GetValue<string>() == "stop")
                            {
                                _stopping = true;
                            }
                        }
                        catch { }
                        break;
                }
            }

            _stopping = true;
            // El hilo de captura suelta su duplicación o RemoteIdd; antes de quitarle el dispositivo.
            if (!captureThread.Join(2000)) Logger.Warning("[SeatAgent] El hilo de captura no terminó a tiempo.");
            for (int i = 0; i < RingSize; i++)
            {
                try { keyedMutexes[i].Dispose(); } catch { }
                try { sharedTextures[i].Dispose(); } catch { }
            }
            try { ctx?.Dispose(); } catch { }
            try { dev?.Dispose(); } catch { }

            Logger.Log("[SeatAgent] Agente finalizado limpiamente.");
            return 0;
        }
    }

    // ── Vigilante de apps bloqueadas (modo solo puestos) ──────────────────────
    // En modo "all" el bloqueo lo hace IFEO antes de que la app arranque; en modo "seats" no se
    // toca IFEO (la consola sigue lanzando la app con normalidad) y es este hilo, dentro de la
    // sesión del puesto, el que cierra cualquier copia de una app bloqueada y muestra el aviso.
    private static void StartBlockWatcher()
    {
        var t = new Thread(BlockWatcherLoop)
        {
            IsBackground = true,
            Name = "SeatAgent_BlockWatcher",
            Priority = ThreadPriority.BelowNormal,
        };
        t.Start();
    }

    private static void BlockWatcherLoop()
    {
        int sessionId = Process.GetCurrentProcess().SessionId;
        while (!_stopping)
        {
            int killed = 0;
            int appCount = 0;
            string? notify = null;
            try
            {
                var apps = ContentBlocker.CurrentState().AppList;
                appCount = apps.Count;
                foreach (var app in apps)
                {
                    string procName = Path.GetFileNameWithoutExtension(app);
                    if (string.IsNullOrEmpty(procName)) continue;
                    Process[] procs;
                    try { procs = Process.GetProcessesByName(procName); }
                    catch { continue; }
                    foreach (var p in procs)
                    {
                        try
                        {
                            if (p.SessionId != sessionId) continue;
                            if (string.Equals(p.ProcessName, "OpenStreamMS", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(p.ProcessName, "OsmsBlock", StringComparison.OrdinalIgnoreCase)) continue;
                            Logger.Log($"[SeatAgent] Cerrando app bloqueada '{app}' (pid={p.Id}) en la sesión {sessionId}.");
                            p.Kill(entireProcessTree: true);
                            killed++;
                            notify = app;
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
            }
            catch { }

            if (killed > 0 && notify is not null) ShowSeatBlockedNotice(notify);
            Thread.Sleep(appCount > 0 ? 120 : 400);
        }
    }

    private static void ShowSeatBlockedNotice(string app)
    {
        try
        {
            string stub = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "OpenStreamMS", "OsmsBlock.exe");
            if (!File.Exists(stub)) return;
            Process.Start(new ProcessStartInfo
            {
                FileName = stub,
                Arguments = "--notify \"" + app + "\"",
                UseShellExecute = false,
            });
        }
        catch { }
    }

    /// <summary>
    /// Hilo de captura: DDA mientras funcione y, si deja de hacerlo en una sesión de RemoteIdd
    /// (Windows 10 tras reconectar la sesión), la imagen del driver hasta que se apague el agente.
    /// </summary>
    private static void CaptureLoop(
        SeatChannel channel,
        ID3D11Device dev,
        ID3D11DeviceContext ctx,
        IDXGIOutput1 output,
        string gdi,
        IDXGIOutputDuplication? dupl,
        RemoteIddFrames? ridd,
        bool riddFallback,
        bool exclusive,
        ID3D11Texture2D[] sharedTextures,
        IDXGIKeyedMutex[] keyedMutexes)
    {
        int ringIdx = 0;
        // Solo si la sesión está en HDR: el anillo es SDR (ver HdrToSdr).
        var hdr = new Lazy<HdrToSdr>(() => new HdrToSdr(dev, () => DisplayTopology.SdrWhiteNits(gdi)),
                                     LazyThreadSafetyMode.None);
        try
        {
            if (dupl is not null)
                ridd = DdaLoop(channel, dev, ctx, output, dupl, riddFallback, hdr, sharedTextures, keyedMutexes, ref ringIdx);
            if (ridd is not null && !_stopping)
                RiddLoop(channel, ctx, ridd, exclusive, hdr, sharedTextures, keyedMutexes, ref ringIdx);
        }
        catch (Exception ex) when (!_stopping) { Logger.Error($"[SeatAgent] La captura se detuvo: {ex.Message}"); }
        catch (Exception) { /* apagando: el canal ya se cerró */ }
        finally
        {
            ridd?.Dispose();
            if (hdr.IsValueCreated) hdr.Value.Dispose();
        }
    }

    /// <summary>Avisa (una vez por bucle) de que la sesión está en HDR y la imagen se pasa a SDR.</summary>
    private static void LogHdr(ref bool logged, HdrToSdr hdr)
    {
        if (logged) return;
        logged = true;
        Logger.Log($"[SeatAgent] La sesión está en HDR: la imagen del puesto se pasa a SDR (blanco SDR {hdr.WhiteNits:0} nits).");
    }

    /// <summary>Captura con DDA. Devuelve RemoteIdd si la captura no vuelve y la sesión lo tiene; si no, null.</summary>
    private static RemoteIddFrames? DdaLoop(
        SeatChannel channel,
        ID3D11Device dev,
        ID3D11DeviceContext ctx,
        IDXGIOutput1 output,
        IDXGIOutputDuplication dupl,
        bool riddFallback,
        Lazy<HdrToSdr> hdr,
        ID3D11Texture2D[] sharedTextures,
        IDXGIKeyedMutex[] keyedMutexes,
        ref int ringIdx)
    {
        RemoteIddFrames? ridd = null;
        bool hdrLogged = false, sizeWarned = false;
        var ringDesc = sharedTextures[0].Description;
        int lastFailure = 0, acquireFailures = 0;
        byte[]? shapeBuffer = null;
        int lastPointerX = -1, lastPointerY = -1;
        bool lastPointerVisible = false;

        Span<byte> framePayload = stackalloc byte[12];
        Span<byte> posPayload = stackalloc byte[20];
        int sent = 0, ringBusy = 0;
        long nextStats = Environment.TickCount64 + 10_000;

        while (!_stopping)
        {
            if (Environment.TickCount64 >= nextStats)
            {
                nextStats += 10_000;
                Logger.Log($"[SeatAgent] 10 s: enviados={sent} anillo_ocupado={ringBusy} entrada={_inputsReceived} " +
                           $"inyección_fallida={Injector.Failures} último_error={Injector.LastError} {Injector.Diagnostics()}");
            }
            var res = dupl.AcquireNextFrame(100, out var info, out var dres);
            if (res == Vortice.DXGI.ResultCode.WaitTimeout) { acquireFailures = 0; continue; }
            if (res.Failure)
            {
                if (res.Code != lastFailure)
                {
                    lastFailure = res.Code;
                    Logger.Warning($"[SeatAgent] AcquireNextFrame: 0x{res.Code:X8}");
                }
                // ACCESS_LOST: cambio de escritorio (pantalla de bloqueo, UAC, Ctrl+Alt+Supr) o de
                // modo: la captura se rehace en el escritorio activo. El escritorio seguro solo se
                // puede capturar como SYSTEM (puestos que piden contraseña); si no, se espera a que
                // vuelva. Cualquier otro fallo deja también esta duplicación inservible: Windows 10
                // da DXGI_ERROR_INVALID_CALL al agente en marcha cuando se reconecta su sesión, y sin
                // rehacerla el bucle giraba sin imagen y sin pausa.
                try { dupl.Dispose(); } catch { }
                var recovery = AfterAcquireFailure(++acquireFailures, riddFallback);
                if (recovery == AcquireRecovery.RemoteIdd && OpenRemoteIdd(dev) is { } r)
                {
                    Logger.Log($"[SeatAgent] AcquireNextFrame sigue fallando (0x{res.Code:X8}): la imagen se lee de RemoteIdd (sesión {r.SessionId}).");
                    return r;
                }
                if (recovery != AcquireRecovery.Recapture) Thread.Sleep(250);   // la captura rehecha vuelve a fallar: sin girar
                var again = Recapture(dev, output, riddFallback, out ridd);
                if (again is null) return ridd;   // apagando, o la imagen sigue por RemoteIdd
                dupl = again;
                continue;
            }
            acquireFailures = 0;

            try
            {
                // ── Cursor Position & Visibility ──
                // DDA solo rellena PointerPosition cuando LastMouseUpdateTime != 0; en los demás
                // fotogramas viene a cero y el cursor saltaría a la esquina.
                bool curVisible = info.PointerPosition.Visible;
                int curX = info.PointerPosition.Position.X;
                int curY = info.PointerPosition.Position.Y;
                if (info.LastMouseUpdateTime != 0)
                {
                    if (curVisible != _ddaVisible) { _ddaVisible = curVisible; _cursorKick.Set(); }
                    // Sin GetCursorPos (escritorio seguro, sin permiso): la posición sale de DDA, como antes.
                    if (!PollerHealthy &&
                        (curX != lastPointerX || curY != lastPointerY || curVisible != lastPointerVisible))
                    {
                        lastPointerX = curX;
                        lastPointerY = curY;
                        lastPointerVisible = curVisible;

                        BinaryPrimitives.WriteInt32LittleEndian(posPayload[0..], curX);
                        BinaryPrimitives.WriteInt32LittleEndian(posPayload[4..], curY);
                        BinaryPrimitives.WriteInt32LittleEndian(posPayload[8..], curVisible ? 1 : 0);
                        BinaryPrimitives.WriteInt64LittleEndian(posPayload[12..], 0);
                        channel.Send(SeatMsg.CursorPos, posPayload);
                    }
                }

                // ── Cursor Shape ──
                if (info.PointerShapeBufferSize > 0)
                {
                    if (shapeBuffer is null || shapeBuffer.Length < info.PointerShapeBufferSize)
                        shapeBuffer = new byte[info.PointerShapeBufferSize];

                    unsafe
                    {
                        fixed (byte* pBuf = shapeBuffer)
                        {
                            var shapeRes = dupl.GetFramePointerShape(
                                info.PointerShapeBufferSize,
                                (IntPtr)pBuf,
                                out uint reqSize,
                                out var shapeInfo);

                            if (shapeRes.Success)
                            {
                                int shapeLen = (int)reqSize;
                                byte[] shapePayload = new byte[24 + shapeLen];
                                BinaryPrimitives.WriteUInt32LittleEndian(shapePayload.AsSpan(0), shapeInfo.Type);
                                BinaryPrimitives.WriteUInt32LittleEndian(shapePayload.AsSpan(4), shapeInfo.Width);
                                BinaryPrimitives.WriteUInt32LittleEndian(shapePayload.AsSpan(8), shapeInfo.Height);
                                BinaryPrimitives.WriteUInt32LittleEndian(shapePayload.AsSpan(12), shapeInfo.Pitch);
                                BinaryPrimitives.WriteInt32LittleEndian(shapePayload.AsSpan(16), shapeInfo.HotSpot.X);
                                BinaryPrimitives.WriteInt32LittleEndian(shapePayload.AsSpan(20), shapeInfo.HotSpot.Y);
                                shapeBuffer.AsSpan(0, shapeLen).CopyTo(shapePayload.AsSpan(24));

                                channel.Send(SeatMsg.CursorShape, shapePayload);
                            }
                        }
                    }
                }

                // ── Desktop Video Frame ──
                if (info.LastPresentTime != 0 && dres is not null)
                {
                    using var frameTex = dres.QueryInterface<ID3D11Texture2D>();
                    // Con la sesión en HDR, DuplicateOutput1 entrega FP16 scRGB: se pasa a SDR.
                    var frameDesc = frameTex.Description;
                    bool hdrFrame = frameDesc.Format == HdrToSdr.HdrFormat;
                    if (!sizeWarned && (frameDesc.Width != ringDesc.Width || frameDesc.Height != ringDesc.Height))
                    {
                        sizeWarned = true;
                        Logger.Warning($"[SeatAgent] La captura entrega {frameDesc.Width}x{frameDesc.Height} y el puesto espera " +
                                       $"{ringDesc.Width}x{ringDesc.Height}: la imagen no se verá bien.");
                    }
                    var km = keyedMutexes[ringIdx];
                    // Clave 0 = el presentador ya la consumió. Clave 1 = fotograma viejo que se saltó
                    // porque llegó otro más nuevo: también se puede reescribir. Sin esta segunda vía
                    // el anillo se atasca en esa textura y la imagen se congela.
                    if (TryAcquire(km, 0, 10) || TryAcquire(km, 1, 0))
                    {
                        try
                        {
                            if (hdrFrame) hdr.Value.Convert(ctx, frameTex, sharedTextures[ringIdx]);
                            else ctx.CopyResource(sharedTextures[ringIdx], frameTex);
                        }
                        finally
                        {
                            km.ReleaseSync(1);
                        }
                        ctx.Flush();
                        if (hdrFrame) LogHdr(ref hdrLogged, hdr.Value);

                        // Cuándo compuso DWM ese fotograma (QPC): el presentador mide desde ahí.
                        long qpc = info.LastPresentTime != 0 ? info.LastPresentTime : Stopwatch.GetTimestamp();
                        BinaryPrimitives.WriteInt32LittleEndian(framePayload[0..], ringIdx);
                        BinaryPrimitives.WriteInt64LittleEndian(framePayload[4..], qpc);
                        channel.Send(SeatMsg.Frame, framePayload);

                        ringIdx = (ringIdx + 1) % sharedTextures.Length;
                        sent++;
                    }
                    else ringBusy++;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[SeatAgent] Error en AcquireNextFrame: {ex.Message}");
            }
            finally
            {
                dres?.Dispose();
                dupl.ReleaseFrame();
            }
        }
        try { dupl.Dispose(); } catch { }
        return null;
    }

    /// <summary>
    /// Captura desde RemoteIdd: cada fotograma nuevo del driver se copia al anillo y se avisa al
    /// presentador. El cursor ya viene dibujado en la imagen (RemoteIdd no declara cursor por
    /// hardware), así que el presentador deja de pintar el suyo.
    /// </summary>
    /// <param name="useEvent">Esperar el aviso del driver. Solo con Sunshine en pausa (puesto
    /// exclusivo): el aviso es de autorreinicio y despertaría a uno de los dos, no a ambos. Si no,
    /// se mira el slot cada milisegundo.</param>
    private static void RiddLoop(
        SeatChannel channel,
        ID3D11DeviceContext ctx,
        RemoteIddFrames ridd,
        bool useEvent,
        Lazy<HdrToSdr> hdr,
        ID3D11Texture2D[] sharedTextures,
        IDXGIKeyedMutex[] keyedMutexes,
        ref int ringIdx)
    {
        _riddMode = true;
        SendCursorHidden(channel);
        var desc = sharedTextures[0].Description;
        uint format = (uint)desc.Format;
        Span<byte> framePayload = stackalloc byte[12];
        ulong lastId = 0, firstSeen = 0, newest = 0;   // publicados por el driver = newest - firstSeen
        int sent = 0, ringBusy = 0, discarded = 0;
        bool warned = false, hdrLogged = false;
        long nextStats = Environment.TickCount64 + 10_000;
        // Con la sesión en HDR, RemoteIdd entrega FP16 scRGB y el anillo es SDR: se convierte.
        bool CanShow(uint dxgiFormat) => dxgiFormat == format ||
            (dxgiFormat == (uint)HdrToSdr.HdrFormat && format == (uint)Format.B8G8R8A8_UNorm);

        timeBeginPeriod(1);
        try
        {
            while (!_stopping)
            {
                if (Environment.TickCount64 >= nextStats)
                {
                    nextStats += 10_000;
                    Logger.Log($"[SeatAgent] 10 s (RemoteIdd): enviados={sent} publicados={newest - firstSeen} anillo_ocupado={ringBusy} descartados={discarded} " +
                               $"entrada={_inputsReceived} inyección_fallida={Injector.Failures} último_error={Injector.LastError} {Injector.Diagnostics()}");
                }
                if (useEvent) ridd.WaitReady(5);
                else Thread.Sleep(1);

                if (ridd.Latest() is not { FrameId: not 0 } latest) continue;
                if (firstSeen == 0) firstSeen = latest.FrameId;
                newest = latest.FrameId;
                if (latest.FrameId == lastId) continue;
                if (latest.Width != desc.Width || latest.Height != desc.Height || !CanShow(latest.DxgiFormat))
                {
                    // Otro modo: el anillo y el presentador tienen el tamaño del arranque.
                    lastId = latest.FrameId;
                    discarded++;
                    if (!warned)
                    {
                        warned = true;
                        Logger.Warning($"[SeatAgent] RemoteIdd entrega {latest.Width}x{latest.Height} (formato {latest.DxgiFormat}) " +
                                       $"y el puesto espera {desc.Width}x{desc.Height} (formato {format}): esos fotogramas no se muestran.");
                    }
                    continue;
                }

                // Clave 1 libre = fotograma que el presentador se saltó: se reescribe sin esperar.
                // Clave 0 = ya lo consumió (o lo está pintando: se le dan 10 ms). Ver DdaLoop.
                var km = keyedMutexes[ringIdx];
                ulong key;
                if (TryAcquire(km, 1, 0)) key = 1;
                else if (TryAcquire(km, 0, 10)) key = 0;
                else { ringBusy++; continue; }

                bool copied = false;
                long qpc = 0;
                try
                {
                    if (ridd.TryAcquire(10, out var src, out var info))
                    {
                        try
                        {
                            if (info.Width == desc.Width && info.Height == desc.Height && CanShow(info.DxgiFormat))
                            {
                                if (info.DxgiFormat == format) ctx.CopyResource(sharedTextures[ringIdx], src);
                                else hdr.Value.Convert(ctx, src, sharedTextures[ringIdx]);
                                copied = true;
                                qpc = info.QpcPresent;
                            }
                            lastId = info.FrameId;
                        }
                        finally { ridd.Release(); }
                    }
                }
                finally { km.ReleaseSync(copied ? 1 : key); }
                if (!copied) continue;
                ctx.Flush();
                if (hdr.IsValueCreated) LogHdr(ref hdrLogged, hdr.Value);

                if (sent == 0) SendCursorHidden(channel);   // por si el cursor rápido mandó una posición justo antes
                BinaryPrimitives.WriteInt32LittleEndian(framePayload[0..], ringIdx);
                BinaryPrimitives.WriteInt64LittleEndian(framePayload[4..], qpc != 0 ? qpc : Stopwatch.GetTimestamp());
                channel.Send(SeatMsg.Frame, framePayload);
                ringIdx = (ringIdx + 1) % sharedTextures.Length;
                sent++;
            }
        }
        finally { timeEndPeriod(1); }
    }

    /// <summary>Le dice al presentador que no pinte cursor: con RemoteIdd ya va en la imagen.</summary>
    private static void SendCursorHidden(SeatChannel channel)
    {
        Span<byte> payload = stackalloc byte[20];
        payload.Clear();
        channel.Send(SeatMsg.CursorPos, payload);
    }

    /// <summary>
    /// Toca dejar DDA y leer de RemoteIdd tras <paramref name="failures"/> intentos seguidos (cada
    /// 250 ms). E_UNEXPECTED es el fallo de Windows 10 en una sesión reconectada, que no vuelve: al
    /// segundo intento. Los demás (cambio de escritorio, bloqueo, UAC) suelen pasar solos y con DDA
    /// el cursor va por la vía rápida: se les dan 2 s.
    /// </summary>
    internal static bool GiveUpOnDuplication(Exception ex, int failures) =>
        failures >= (ex.HResult == unchecked((int)0x8000FFFF) ? 2 : 8);

    internal enum AcquireRecovery { Recapture, WaitAndRecapture, RemoteIdd }

    /// <summary>
    /// Qué hacer tras <paramref name="failures"/> fallos seguidos de AcquireNextFrame (sin contar
    /// los de "no hay fotograma nuevo"). El primero se rehace la captura en el acto, como siempre
    /// con ACCESS_LOST. Si la captura rehecha vuelve a fallar, con 250 ms entre intentos para no
    /// girar. A los 8 (unos 2 s) una sesión de RemoteIdd pasa a leer del driver, como cuando
    /// DuplicateOutput no vuelve (<see cref="GiveUpOnDuplication"/>).
    /// </summary>
    internal static AcquireRecovery AfterAcquireFailure(int failures, bool riddFallback) =>
        riddFallback && failures >= 8 ? AcquireRecovery.RemoteIdd
        : failures > 1               ? AcquireRecovery.WaitAndRecapture
        :                              AcquireRecovery.Recapture;

    /// <summary>RemoteIdd de la sesión de este proceso, si la sesión va por RemoteIdd.</summary>
    private static RemoteIddFrames? OpenRemoteIdd(ID3D11Device dev)
    {
        var ridd = RemoteIddFrames.TryOpen((uint)Process.GetCurrentProcess().SessionId, dev);
        // Tras reconectar, DXGI puede dar DEVICE_REMOVED por la salida vieja: se anota si el
        // dispositivo (el del adaptador que renderiza, donde se abre la textura) sigue vivo.
        if (ridd is not null && dev.DeviceRemovedReason is { Failure: true } removed)
            Logger.Warning($"[SeatAgent] El dispositivo D3D11 del agente no está disponible (0x{removed.Code:X8}): la imagen de RemoteIdd puede no llegar.");
        return ridd;
    }

    /// <summary>HRESULT de una excepción de Vortice en una línea (su mensaje ocupa varias).</summary>
    private static string ShortError(Exception ex) => $"0x{ex.HResult:X8}";

    /// <summary>
    /// Manda la posición del cursor en cuanto cambia: se despierta con cada movimiento inyectado
    /// (o cada 1 ms, para lo que muevan las aplicaciones). Mide desde que se leyó el ratón.
    /// </summary>
    private static void CursorPoller(SeatChannel channel, int offX, int offY)
    {
        timeBeginPeriod(1);
        try
        {
            Injector.AttachThreadToInputDesktop();
            var latency = new SeatLatency("lectura→cursor");
            Span<byte> payload = stackalloc byte[20];
            int lastX = int.MinValue, lastY = int.MinValue;
            bool lastVisible = false;
            long nextAttach = 0, nextStats = Environment.TickCount64 + 10_000;
            while (!_stopping)
            {
                _cursorKick.WaitOne(1);
                long now = Environment.TickCount64;
                if (now >= nextStats)
                {
                    nextStats = now + 10_000;
                    if (latency.Flush() is { Length: > 0 } st) Logger.Log($"[SeatAgent] 10 s:{st}");
                }
                if (!Injector.TryGetCursorPos(out int x, out int y))
                {
                    // Cambio de escritorio (bloqueo, UAC): se vuelve a enganchar; mientras, manda DDA.
                    if (now >= nextAttach) { nextAttach = now + 250; Injector.AttachThreadToInputDesktop(); }
                    continue;
                }
                Volatile.Write(ref _pollerOkTick, now);
                if (_riddMode) continue;   // el cursor va en la imagen de RemoteIdd
                x -= offX; y -= offY;
                // Some RDP sessions (FreeRDP) report the pointer as not visible to Desktop Duplication
                // even on the normal desktop; while the input desktop is reachable the cursor must be drawn.
                bool visible = true;
                if (x == lastX && y == lastY && visible == lastVisible) continue;
                bool hiddenMove = !visible && !lastVisible;   // juego con el cursor oculto: no hay nada que pintar
                lastX = x; lastY = y; lastVisible = visible;
                if (hiddenMove) { Interlocked.Exchange(ref _pendingMoveQpc, 0); continue; }

                long src = Interlocked.Exchange(ref _pendingMoveQpc, 0);
                if (src != 0 && SeatLatency.Ms(src, Stopwatch.GetTimestamp()) > 100) src = 0;   // movimiento que no movió nada (borde)
                latency.AddSince(src);
                BinaryPrimitives.WriteInt32LittleEndian(payload[0..], x);
                BinaryPrimitives.WriteInt32LittleEndian(payload[4..], y);
                BinaryPrimitives.WriteInt32LittleEndian(payload[8..], visible ? 1 : 0);
                BinaryPrimitives.WriteInt64LittleEndian(payload[12..], src);
                if (_riddMode) continue;   // pasó a RemoteIdd mientras tanto: ya no se pinta cursor aparte
                try { channel.Send(SeatMsg.CursorPos, payload); }
                catch { break; }   // tubería cerrada: el agente se está apagando
            }
        }
        catch (Exception ex) { Logger.Warning($"[SeatAgent] Cursor rápido detenido: {ex.Message}"); }
        finally { timeEndPeriod(1); }
    }

    /// <summary>
    /// Sube la prioridad de GPU del dispositivo (copias y presentación son poca cosa, pero con la GPU
    /// llena del juego esperarían turno). Hace falta SeIncreaseBasePriorityPrivilege: sin él, se queda igual.
    /// </summary>
    internal static void TryRaiseGpuPriority(ID3D11Device dev, string who)
    {
        try
        {
            using var dxgi = dev.QueryInterface<IDXGIDevice>();
            var r = dxgi.SetGPUThreadPriority(7);
            Logger.Log(r.Success ? $"[Seats] Prioridad de GPU alta para el {who}."
                                 : $"[Seats] Prioridad de GPU del {who} sin cambiar (0x{r.Code:X8}).");
        }
        catch (Exception ex) { Logger.Log($"[Seats] Prioridad de GPU del {who} sin cambiar: {ex.Message}"); }
    }

    /// <summary>
    /// Rehace la duplicación en el escritorio de entrada actual. null si el agente se está apagando
    /// o si la captura no vuelve en una sesión de RemoteIdd: entonces <paramref name="ridd"/> trae
    /// la imagen del driver (Windows 10 tras reconectar la sesión con el puesto encendido).
    /// </summary>
    private static IDXGIOutputDuplication? Recapture(ID3D11Device dev, IDXGIOutput1 output, bool riddFallback,
                                                     out RemoteIddFrames? ridd)
    {
        ridd = null;
        string? lastError = null;
        int failures = 0;
        while (!_stopping)
        {
            string desktop = Injector.AttachThreadToInputDesktop();
            try
            {
                var dupl = Duplicate(output, dev);
                Logger.Log($"[SeatAgent] Captura rehecha en el escritorio '{desktop}'.");
                return dupl;
            }
            catch (Exception ex)
            {
                string err = $"{desktop}: {ex.Message}";
                if (err != lastError) Logger.Warning($"[SeatAgent] Sin captura por ahora ({err}); reintentando.");
                lastError = err;
                if (riddFallback && GiveUpOnDuplication(ex, ++failures) && OpenRemoteIdd(dev) is { } r)
                {
                    Logger.Log($"[SeatAgent] La captura no vuelve ({ShortError(ex)}): la imagen se lee de RemoteIdd (sesión {r.SessionId}).");
                    ridd = r;
                    return null;
                }
                Thread.Sleep(250);
            }
        }
        return null;
    }

    /// <summary>
    /// Duplica la salida pidiendo también FP16 (DuplicateOutput1). Con la sesión en HDR,
    /// DuplicateOutput a secas entrega 8 bits recortando el scRGB sin el blanco SDR y el puesto sale
    /// quemado; así llega FP16 y se pasa a SDR (HdrToSdr). Sin HDR llega B8G8R8A8, como antes.
    /// Si DuplicateOutput1 no está o falla por otra cosa, DuplicateOutput como siempre (los fallos
    /// del escritorio, como el UAC o el bloqueo, los vuelve a dar y los trata quien llama).
    /// </summary>
    private static IDXGIOutputDuplication Duplicate(IDXGIOutput1 output, ID3D11Device dev)
    {
        Exception? duplicate1Error = null;
        using (var o5 = output.QueryInterfaceOrNull<IDXGIOutput5>())
        {
            if (o5 is not null)
            {
                // DuplicateOutput1 pide conciencia de PPP por monitor: por si el proceso no la
                // pudo declarar (Run), se pone en este hilo mientras se llama.
                IntPtr previous = SetThreadDpiAwarenessContext(PerMonitorAwareV2);
                try { return o5.DuplicateOutput1(dev, [HdrToSdr.HdrFormat, Format.B8G8R8A8_UNorm]); }
                catch (Exception ex) { duplicate1Error = ex; }
                finally { if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous); }
            }
        }
        var dupl = output.DuplicateOutput(dev);
        // Solo si el que falla es DuplicateOutput1 (si falla el escritorio, fallan los dos).
        if (duplicate1Error is not null && Interlocked.Exchange(ref _duplicate1Logged, 1) == 0)
            Logger.Log($"[SeatAgent] DuplicateOutput1 no disponible ({ShortError(duplicate1Error)}): se captura en 8 bits.");
        return dupl;
    }

    private static IDisposable? StartAudio(SeatChannel channel)
    {
        try
        {
            using var mm = new MMDeviceEnumerator();
            MMDevice? dev = null;
            try { dev = mm.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); }
            catch (COMException ex) when ((uint)ex.HResult == 0x80070490) { }   // ELEMENT_NOT_FOUND
            if (dev is null)
            {
                // Sin "Remote Audio" en la sesión no hay nada que capturar y el puesto queda mudo.
                // Es un fallo de Windows (pasa igual con mstsc), pero hay que dejarlo visible:
                // con el nivel por defecto (Error) un Warning no llegaba al log.
                const string msg = "La sesión del puesto no tiene ningún dispositivo de reproducción " +
                                   "(Windows no creó \"Remote Audio\"): el puesto no tendrá sonido.";
                Logger.Error($"[SeatAgent] {msg}");
                channel.SendJson(new JsonObject { ["op"] = "audio_missing", ["reason"] = msg });
                return null;
            }

            var cap = new LowLatencyLoopback(dev, 10);
            var f = cap.WaveFormat;
            bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat ||
                           (f.Encoding == WaveFormatEncoding.Extensible && f.BitsPerSample == 32);

            channel.SendJson(new JsonObject
            {
                ["op"] = "audio_format",
                ["sampleRate"] = f.SampleRate,
                ["channels"] = f.Channels,
                ["bits"] = isFloat ? f.BitsPerSample : -f.BitsPerSample
            });

            cap.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded > 0 && !_stopping)
                {
                    channel.Send(SeatMsg.Audio, e.Buffer.AsSpan(0, e.BytesRecorded));
                }
            };

            cap.StartRecording();
            Logger.Log($"[SeatAgent] Captura de audio loopback iniciada: {f}");
            return cap;
        }
        catch (Exception ex)
        {
            Logger.Warning($"[SeatAgent] No se pudo inicializar la captura de audio: {ex.Message}");
            return null;
        }
    }

    /// <summary>AcquireSync crudo con timeout sobre IDXGIKeyedMutex.</summary>
    public static unsafe bool TryAcquire(IDXGIKeyedMutex km, ulong key, uint ms)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, ulong, uint, int>)(*(void***)km.NativePointer)[8];
        return fn(km.NativePointer, key, ms) == 0;
    }
}

/// <summary>WASAPI loopback con búfer reducido a 10 ms (el default de NAudio es 100 ms).</summary>
internal sealed class LowLatencyLoopback(MMDevice dev, int bufferMs) : WasapiCapture(dev, false, bufferMs)
{
    protected override AudioClientStreamFlags GetAudioClientStreamFlags() => AudioClientStreamFlags.Loopback;
}

/// <summary>Inyecta eventos de ratón y teclado dentro de la sesión con SendInput.</summary>
internal sealed class Injector
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public MOUSEINPUT mi;
        [FieldOffset(8)] public KEYBDINPUT ki;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XDOWN = 0x0080;
    private const uint MOUSEEVENTF_XUP = 0x0100;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;

    private const ushort RI_KEY_BREAK = 0x01;
    private const ushort RI_KEY_E0 = 0x02;
    private const ushort RI_KEY_E1 = 0x04;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr hObj, int nIndex, char[] pvInfo, int nLength, out int lpnLengthNeeded);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private long _nextDesktopCheck;

    /// <summary>
    /// SendInput solo llega al escritorio de entrada (Default, o Winlogon durante el inicio de
    /// sesión, el bloqueo o una reconexión). Se vuelve a comprobar cada medio segundo y cada vez
    /// que SendInput falla: si el agente se quedara con el de la reconexión, la entrada se
    /// perdería entera aunque la sesión ya muestre el escritorio normal.
    /// </summary>
    public void EnsureInputDesktop(bool force = false)
    {
        long now = Environment.TickCount64;
        if (!force && now < _nextDesktopCheck) return;
        _nextDesktopCheck = now + 500;
        try
        {
            IntPtr hDesk = OpenInputDesktop(0, false, 0x10000000 /*GENERIC_ALL*/);
            if (hDesk == IntPtr.Zero) return;
            string input = DesktopName(hDesk), current = DesktopName(GetThreadDesktop(GetCurrentThreadId()));
            if (!string.Equals(input, current, StringComparison.OrdinalIgnoreCase))
            {
                if (SetThreadDesktop(hDesk))
                    Logger.Log($"[SeatAgent] Inyectando en el escritorio '{input}' (antes '{current}').");
                else
                    Logger.Warning($"[SeatAgent] No se pudo pasar al escritorio '{input}': {Marshal.GetLastWin32Error()}");
            }
            CloseDesktop(hDesk);   // si es el del hilo, el sistema lo mantiene abierto
        }
        catch { /* best effort */ }
    }

    /// <summary>
    /// Pasa el hilo que llama al escritorio de entrada actual (Default, o Winlogon si la sesión
    /// está bloqueada) y devuelve su nombre, o "inaccesible" si no hay permiso (no SYSTEM).
    /// </summary>
    public static string AttachThreadToInputDesktop()
    {
        IntPtr hDesk = OpenInputDesktop(0, false, 0x10000000 /*GENERIC_ALL*/);
        if (hDesk == IntPtr.Zero) return $"inaccesible ({Marshal.GetLastWin32Error()})";
        string name = DesktopName(hDesk);
        if (!SetThreadDesktop(hDesk)) name += $" (SetThreadDesktop {Marshal.GetLastWin32Error()})";
        CloseDesktop(hDesk);   // si es el del hilo, el sistema lo mantiene abierto
        return name;
    }

    private static string DesktopName(IntPtr hDesk)
    {
        var buf = new char[256];
        return hDesk != IntPtr.Zero && GetUserObjectInformation(hDesk, 2 /*UOI_NAME*/, buf, buf.Length * 2, out _)
            ? new string(buf).Split('\0')[0]
            : "";
    }

    public static int Failures, LastError;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, char[] buf, int max);

    /// <summary>Posición del cursor (punto caliente) en coordenadas de la sesión; false si el hilo no está en el escritorio de entrada.</summary>
    public static bool TryGetCursorPos(out int x, out int y)
    {
        bool ok = GetCursorPos(out var p);
        x = p.X; y = p.Y;
        return ok;
    }

    /// <summary>Cursor, ventana activa y escritorio de entrada de la sesión (diagnóstico).</summary>
    public static string Diagnostics()
    {
        string cursor = GetCursorPos(out var p) ? $"{p.X},{p.Y}" : $"error {Marshal.GetLastWin32Error()}";
        IntPtr fg = GetForegroundWindow();
        string fore = "ninguna";
        if (fg != IntPtr.Zero)
        {
            GetWindowThreadProcessId(fg, out uint pid);
            var cls = new char[128];
            int n = GetClassName(fg, cls, cls.Length);
            string proc = "?";
            try { proc = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { }
            fore = $"{proc}/{new string(cls, 0, n)}";
        }
        IntPtr hDesk = OpenInputDesktop(0, false, 0x0001 /*DESKTOP_READOBJECTS*/);
        string input = hDesk != IntPtr.Zero ? DesktopName(hDesk) : $"inaccesible ({Marshal.GetLastWin32Error()})";
        if (hDesk != IntPtr.Zero) CloseDesktop(hDesk);
        return $"cursor={cursor} activa={fore} escritorio_entrada={input}";
    }

    private void Send(INPUT input)
    {
        if (SendInput(1, [input], Marshal.SizeOf<INPUT>()) == 0)
        {
            // Escritorio de entrada cambiado (o bloqueado): reintentar una vez en el actual.
            EnsureInputDesktop(force: true);
            if (SendInput(1, [input], Marshal.SizeOf<INPUT>()) == 0)
            {
                LastError = Marshal.GetLastWin32Error();
                Interlocked.Increment(ref Failures);
            }
        }
    }

    public void Inject(SeatInputEvent ev)
    {
        EnsureInputDesktop();

        if (ev.Kind == SeatInputEvent.Mouse)
        {
            uint flags = (ev.Dx != 0 || ev.Dy != 0) ? MOUSEEVENTF_MOVE : 0;
            uint mouseData = 0;

            if ((ev.Flags & 0x0001) != 0) flags |= MOUSEEVENTF_LEFTDOWN;
            if ((ev.Flags & 0x0002) != 0) flags |= MOUSEEVENTF_LEFTUP;
            if ((ev.Flags & 0x0004) != 0) flags |= MOUSEEVENTF_RIGHTDOWN;
            if ((ev.Flags & 0x0008) != 0) flags |= MOUSEEVENTF_RIGHTUP;
            if ((ev.Flags & 0x0010) != 0) flags |= MOUSEEVENTF_MIDDLEDOWN;
            if ((ev.Flags & 0x0020) != 0) flags |= MOUSEEVENTF_MIDDLEUP;
            if ((ev.Flags & 0x0040) != 0) { flags |= MOUSEEVENTF_XDOWN; mouseData = 1; }
            if ((ev.Flags & 0x0080) != 0) { flags |= MOUSEEVENTF_XUP; mouseData = 1; }
            if ((ev.Flags & 0x0100) != 0) { flags |= MOUSEEVENTF_XDOWN; mouseData = 2; }
            if ((ev.Flags & 0x0200) != 0) { flags |= MOUSEEVENTF_XUP; mouseData = 2; }
            if ((ev.Flags & 0x0400) != 0) { flags |= MOUSEEVENTF_WHEEL; mouseData = (uint)ev.Data; }
            if ((ev.Flags & 0x0800) != 0) { flags |= MOUSEEVENTF_HWHEEL; mouseData = (uint)ev.Data; }

            var input = new INPUT
            {
                type = INPUT_MOUSE,
                mi = new MOUSEINPUT
                {
                    dx = ev.Dx,
                    dy = ev.Dy,
                    mouseData = mouseData,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            };
            Send(input);
        }
        else if (ev.Kind == SeatInputEvent.Keyboard && (ev.Flags & RI_KEY_E1) != 0)
        {
            // Pausa (E1 1D 45): no se puede mandar como scancode; va por su tecla virtual.
            var input = new INPUT
            {
                type = INPUT_KEYBOARD,
                ki = new KEYBDINPUT { wVk = 0x13 /*VK_PAUSE*/, dwFlags = (ev.Flags & RI_KEY_BREAK) != 0 ? KEYEVENTF_KEYUP : 0 }
            };
            Send(input);
        }
        else if (ev.Kind == SeatInputEvent.Keyboard)
        {
            uint flags = KEYEVENTF_SCANCODE;
            if ((ev.Flags & RI_KEY_BREAK) != 0) flags |= KEYEVENTF_KEYUP;
            if ((ev.Flags & RI_KEY_E0) != 0) flags |= KEYEVENTF_EXTENDEDKEY;

            var input = new INPUT
            {
                type = INPUT_KEYBOARD,
                ki = new KEYBDINPUT
                {
                    wScan = ev.Code,
                    wVk = 0,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            };
            Send(input);
        }
    }
}
