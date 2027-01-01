# ComChat — живой захват экрана и его раздача (WPF + FFmpeg)

Десктопное приложение на **C# / WPF (.NET 8, `net8.0-windows`)** — набор «живых» пайплайнов
работы с экраном: захват десктопа через FFmpeg **внутри процесса** (без внешнего
`ffmpeg.exe`), вывод кадров в GUI несколькими способами и раздача потока по LAN по UDP.

UI построен на **WPF-UI (Fluent)**: навигация по страницам, DI-контейнер
(`Microsoft.Extensions.Hosting`), MVVM (`CommunityToolkit.Mvvm`).



<img src="git_res/title2.gif" />



---

## Что это за проект и что он делает

Приложение показывает живой экран Windows и умеет отдавать этот поток тремя режимами,
каждый — отдельная страница интерфейса:

| Страница | Класс | Пайплайн |
|---|---|---|
| **Video Screen** | `Views/Pages/VideoCatcher` | zero-latency H.264: gdigrab → NV12 → H.264 → декодер → `WriteableBitmap` |
| **Jpeg Screen** | `Views/Pages/ScreenTranslation` | raw RGB24 → JPEG (ImageSharp) → кадр |
| **UDP Video** | `Views/Pages/UdpVideoPage` | приём UDP LAN-потока (сборка кадров) → `WriteableBitmap` |

Дополнительно продюсер Video Screen **вещает отрисованный поток по UDP в LAN**
(broadcast/unicast), а страница UDP Video его принимает — замкнутый end-to-end
контур «захват → кодирование → LAN → рендер» внутри одного приложения.

---

## Как он работает (архитектура)

### 1. Захват — FFmpeg внутри процесса
- Внешнего процесса нет: пакет **FFmpeg.AutoGen 4.4.0** биндит нативные DLL
  FFmpeg **4.4 x64** из `Resources/ffmpeg44` (`avcodec-58`, `avformat-58`,
  `avutil-56`, `swscale-5`, `swresample-3`, `avdevice-58`, `avfilter-7`,
  `postproc-55` + MinGW runtime); DLL копируются в корень выхода.
- Захват: **gdigrab** (avdevice, имя `"desktop"`), кадры BMP декодируются
  avcodec, затем `sws_scale` в целевой формат.
- `Services/FFMPEGProcessService` — единый сервис захвата с двумя режимами
  (`FFmpegMode.H264` и `FFmpegMode.RawVideo`), пресетами качества и счётчиками
  статистики (закодированные кадры, зазоры между кадрами, байты).

### 2. Video Screen — zero-latency H.264
- Кадр → `sws_scale` в **NV12** → энкодер H.264 (кандидаты по порядку:
  `libx264`, `h264_nvenc`, `h264_qsv`, `h264_mf`; zero-latency-настройки под
  каждый: `preset p1/ll`, `tune ull`, `zerolatency`, `rc-lookahead=0`).
  NV12 выбран вместо планарного YUV420P — HW-энкодеры некорректно читали
  YUV420P (вертикальные полосы); NV12 это устранило.
- Пакеты энкодера (**Annex-B, один access unit**) отдаются подписчику
  `OnH264Packet(data, size, keyframe, captureTicks)` — **без мультиплексора и без FFME**.
- pts кадров выставляется по **wallClock реального времени**
  (`ElapsedMilliseconds * captureFps / 1000`), `gop_size = fps` — поток
  синхронизирован с реальным временем.
- `Services/LowLatencyH264Decoder` — декодер без демуксера/часов/буфера
  воспроизведения: `AV_CODEC_FLAG_LOW_DELAY`, `thread_count=1`; каждый пакет
  декодируется сразу, кадр конвертируется в **BGR24** в double-buffer; GUI по
  событию `FrameReady` забирает newest-кадр. При отставании очередь (8 пакетов)
  дропается до ближайшего keyframe — задержка не накапливается.
- Меню «Качество»: **1080p / 720p / 480p / 360p / 240p / 144p**
  (разрешение + CRF в `FFMPEGProcessService.QualityPresets`); размеры чётные,
  апскейл выше источника не выполняется.
- Строка статистики (обновление 1 раз/с): `fps, encFps, frame kb, bitrate,
  capture avg/max gap, pipeline ms, decode ms, queue, dropped, udp sent/dropped,
  encoder, quality`.

### 3. Jpeg Screen — raw → JPEG
- `FFMPEGProcessService` в режиме `RawVideo` (1600x900) отдаёт плотные RGB24-кадры;
  страница собирает кадр из чанков с версионированием (рендерятся только реально
  пришедшие кадры).
- `Services/JpegConverter` (ImageSharp): энкодер кэшируется по значению качества,
  выходной `MemoryStream` переиспользуется, вход оборачивается в `Image<Rgb24>`
  **без копии пикселей**; JPEG в YCbCr 4:1:0. Кнопки качества меняют q.

### 4. UDP LAN интерфейс — MemoryPack + AOT
- `Services/UdpLanVideoService`:
  - `UdpVideoChunkHeader` — `[MemoryPackable] partial class`; сериализуется
    **source-generated сериализатором MemoryPack** → AOT-safe, без рефлексии.
    Поля: magic `"CHVM"`, версия, формат, seq, FrameId, ChunkIndex/ChunkCount,
    Width/Height, CaptureTicks.
  - `UdpLanVideoPublisher` — BGR24-кадр режется на сегменты по 1400 байт
    (в пределах MTU); разметка дейтаграммы
    `[2 байта длины заголовка][MemoryPack-заголовок][payload]`; отправка
    broadcast/unicast (`Start(host, port, localBind)`); копия в пул-буфер +
    фоновый отправитель; при отставании очереди (8 кадров) старые дропаются —
    вывод живой, задержка не накапливается.
  - `UdpLanVideoReceiver` — слушает порт, собирает сегменты кадров, отдаёт
    цельные BGR24-кадры событием `FrameReceived`; неполные кадры отбрасываются;
    приёмный буфер сокета 8 МБ.
- Проверено: loopback-тест побайтовой целостности (PASS), пропускная способность
  (unicast 1080p@30fps — 60/60 кадров; broadcast на виртуализованных сетях медленнее).

### 5. UDP Video — страница чтения потока
- `Views/Pages/UdpVideoPage`: поле порта (дефолт 41999), кнопки Start/Stop,
  статистика `fps / received / lost / running / port`; приёмник стартует при
  показе страницы и останавливается при уходе; newest-кадр копируется в
  `WriteableBitmap` на тике рендера WPF (коалесинг через `renderPending`).

### 6. Рендер и отладка
- Все видеовыходы — событийный рендер: `FrameReady`/`FrameReceived` → коалесинг →
  `Dispatcher.BeginInvoke(Render)` → копия в `WriteableBitmap` (Bgr24).
- `Services/CrashLog` — `crashlog.txt` с таймстампами; обработчики
  `AppDomain.UnhandledException`, `TaskScheduler.UnobservedTaskException`,
  `DispatcherUnhandledException` (не роняют приложение).
- Приоритет процесса выставляется в **Normal** при старте (Idle задыхал пайплайн).
- `Resources/Compressor` — Brotli-сжатие (`Memory<byte>`), `Models/AppConfig` —
  папка/имя файла конфигурации.

---

## Библиотеки (актуальный состав `ComChat.csproj`)

- **FFmpeg.AutoGen 4.4.0** — managed-биндинги нативного FFmpeg 4.4 (захват/декод/кодирование/sws).
- **MemoryPack 1.9.2** — AOT-safe сериализация заголовков UDP-сегментов (source generator).
- **SixLabors.ImageSharp 3.1.12** — JPEG-кодирование кадров (Jpeg Screen).
- **WPF-UI 4.2.0** + **WPF-UI.DependencyInjection 4.2.0** — Fluent UI, NavigationView, DI-страницы.
- **Microsoft.Extensions.Hosting 10.0.1** — generic host, DI-контейнер, конфигурация.
- **CommunityToolkit.Mvvm 8.4.0** — `ObservableObject`, `[ObservableProperty]`.
- Встроенные: `System.Buffers` (ArrayPool), `System.IO.Compression` (Brotli).

Ранние версии README перечисляли **FFME.Windows** — он **удалён** из проекта
(FFME заменён собственным `LowLatencyH264Decoder`).

---

## Что разработано по пунктам (текущее состояние)





- [x]  Захват экрана через FFmpeg внутри процесса (gdigrab, avdevice).
- [x]  Выходные изображения на основе raw BGR24-кадров (пайплайн Jpeg Screen).
- [x]  Сжатие raw-видеопотока в JPEG (ImageSharp, zero-copy, кэш энкодера по качеству).
- [x]  Выход на основе H.264 (Video Screen) — собственный zero-latency декодер
   вместо FFME; NV12 вместо YUV420P (исправлены битые/полосатые кадры).
   
- [x] Меню «Качество»: 1080p / 720p / 480p / 360p / 240p / 144p (разрешение + CRF).
- [x] Синхронизация кадров с реальным временем: pts по wallClock, gop = fps,
   backpressure-дропы при отставании консюмера.
   
- [x] UDP LAN интерфейс видеопотока на MemoryPack + AOT (publisher + receiver).
- [x] GUI-страница «UDP Video» для чтения LAN-потока (порт, Start/Stop, статистика, рендер).
- [x] Диагностика: crashlog.txt, необработанные исключения, статистические строки,
   приоритет процесса Normal.
   
- [x] Сборка: self-contained single-file (`PublishSingleFile`, `SelfContained`),
    выход `bin/Debug/net8.0-windows8.0/win-x64`.

### Известные ограничения / направление дальше
- Broadcast-путь UDP на виртуализованных сетях медленный (~1.8 с/кадр при 1080p);
  unicast быстрый. Возможны даунскейл/список целей для UDP.
- Стартовая задержка live-пайплайна минимальна (zero-latency декодер), но первый
  keyframe идёт после инициализации захвата/энкодера (~0.5 с).

---

## Сборка и запуск

```
dotnet build ffmpegScreenCapture/ComChat.sln -c Debug
```

Выход: `ffmpegScreenCapture/ComChat/bin/Debug/net8.0-windows8.0/win-x64/`
(self-contained; нативные DLL FFmpeg копируются рядом с `ComChat.exe`).
Запуск: `ComChat.exe`. Отладка падений: `crashlog.txt` рядом с exe.