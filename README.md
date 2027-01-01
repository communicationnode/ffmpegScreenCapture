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
| **UDP Video** | `Views/Pages/UdpVideoPage` | приём H.264 по UDP → сборка access units → `LowLatencyH264Decoder` → `WriteableBitmap` |

Дополнительно продюсер Video Screen **вещает закодированный H.264-поток в LAN
двумя раздами**: своим протоколом H.264/UDP (порт 41999 — для страницы
UDP Video) и MPEG-TS/UDP для VLC (порт 42000, `udp://@:42000` — см. раздел
5.1). Страница UDP Video принимает первый разряд и декодирует его —
замкнутый end-to-end контур «захват → кодирование → LAN → декодирование → рендер»
внутри одного приложения.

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
- Пакеты энкодера (**Annex-B, один access unit**) раздаются трём подписчикам
  (`OnH264Packet` в `VideoCatcher`): локальному `LowLatencyH264Decoder`,
  UDP-передатчику своего протокола (41999) и MPEG-TS-паблишеру для VLC
  (42000, если разрешён в настройках). Никакого пре-буфера и ожидания пробинга —
  первый кадр идёт сразу; вызовы сериализованы, паблишеры можно звать из разных потоков.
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
  capture avg/max gap, pipeline ms, decode ms, queue, dropped, udp sent pkts /
  dropped, vlc on|off + pkts/dgram/err, encoder, quality`.

### 3. Jpeg Screen — raw → JPEG
- `FFMPEGProcessService` в режиме `RawVideo` (1600x900) отдаёт плотные RGB24-кадры;
  страница собирает кадр из чанков с версионированием (рендерятся только реально
  пришедшие кадры).
- `Services/JpegConverter` (ImageSharp): энкодер кэшируется по значению качества,
  выходной `MemoryStream` переиспользуется, вход оборачивается в `Image<Rgb24>`
  **без копии пикселей**; JPEG в YCbCr 4:1:0. Кнопки качества меняют q.

### 4. UDP LAN интерфейс — транспорт H.264 (Annex-B)
- `Services/UdpLanVideoService`:
  - По сети передаётся **закодированный H.264 access unit** (Annex-B пакет
    энкодера, тот же, что идёт в `LowLatencyH264Decoder`), а не готовый
    BGR24-кадр. Трафик падает на порядки (Mbps вместо Гбит/с), копирование и
    пофрагментная нарезка сырого кадра в UI-потоке убраны.
  - `UdpVideoChunkHeader` — фиксированный 40-байтный заголовок, вручную через
    `BinaryPrimitives` (little-endian, без аллокаций и рефлексии): magic
    `"CHVM"`, версия 2, формат 1 (H.264 Annex-B), flags (bit0 = keyframe),
    seq, FrameId, ChunkIndex/ChunkCount, PacketBytes, ChunkSize, CaptureTicks.
  - `UdpLanVideoPublisher` — принимает пакеты энкодера
    (`Publish(IntPtr/byte[], length, keyframe, captureTicks)`), копирует в
    пул-буфер и отдаёт фоновому отправителю; режет на фрагменты по 1400 байт
    (40 + 1400 = 1440 < MTU 1472); шлёт через сырой `Socket`
    (`SendTo` span-перегрузка, переиспользуемый буфер дейтаграммы);
    broadcast/unicast (`Start(host, port, localBind)`), буфер отправки 4 МБ.
    При переполнении очереди (8 пакетов): keyframe замещает очередь,
    P-пакет дропается; разрыв в `FrameId` сигнализирует приёмнику о потере.
    Счётчики: `SentPackets / DroppedPackets / SentDatagrams / SentBytes`.
  - `UdpLanVideoReceiver` — сырой `Socket`, переиспользуемый буфер приёма,
    приёмный буфер сокета 8 МБ; фрагменты копируются сразу в арендованный
    пул-буфер пакета по смещению `ChunkIndex * ChunkSize` (битовая карта
    дублей, финальной склейки нет). Готовый пакет отдаётся событием
    `PacketReceived(UdpLanVideoPacket)`, потеря — событием `PacketLost`
    (недобранные пакеты, разрыв `FrameId`).
- Проверено loopback-тестом: побайтовая целостность 120 пакетов
  (до 300 КБ, keyframe/P-флаги) и срабатывание `PacketLost` на пропущенном
  фрагменте и разрыве нумерации (PASS).

### 5. UDP Video — страница чтения потока
- `Views/Pages/UdpVideoPage`: поле порта (дефолт 41999), кнопки Start/Stop;
  `UdpLanVideoReceiver` → `PacketReceived` → `LowLatencyH264Decoder.Enqueue`
  (копия в пул-буфер), `PacketLost` → `NotifyLoss` (сброс очереди и ожидание
  следующего keyframe); `FrameReady` → коалесинг `renderPending` →
  `RenderLatestFrame` на UI-потоке (`CopyLatestFrame` прямо в backbuffer
  `WriteableBitmap`). Статистика: `fps / packets / lost / dgram / decoded /
  decDropped / queue / pipeline / decode / running / port`.

### 5.1. Доп. LAN-трансляция для VLC (MPEG-TS over UDP)
- Разрешение: `Settings` → «LAN streaming» → чекбокс «Разрешить доп.
  LAN-трансляцию для VLC» (`SettingsViewModel.VlcStreamEnabled`).
  Настройка хранится в `%LocalAppData%\ComChat\settings.json`
  (`Services/LanStreamSettings`, singleton в DI, событие `Changed`).
- `Services/LanMpegTsPublisher`: те же H.264 Annex-B пакеты энкодера
  (`OnH264Packet` в `VideoCatcher`) муксятся в MPEG-TS через `avformat`
  (`avformat_alloc_output_context2(..., "mpegts", null)`), вывод идёт через
  кастомный `AVIOContext` write-callback прямо в UDP-сокет. Буфер AVIO =
  7×188 = 1316 байт (7 TS-пакетов в дейтаграмме), `avio_flush` после каждого
  кадра. SPS/PPS из первого keyframe извлекаются в Annex-B extradata.
  PTS/DTS в 90 кГц из `captureTicks`. Включение/выключение настройки на лету
  стартует/останавливает паблишер; рестарт качества пересоздаёт его с новым
  разрешением.
- Адресация (`LanStreamSettings.ResolveVlcEndpoints`): пустой `VlcTargetHost`
  = directed broadcast каждого активного IPv4-интерфейса (например
  `192.168.31.255`) + `255.255.255.255`; заданный адрес (один или список
  через запятую) = unicast. Порт настраивается (`VlcPort`, дефолт 42000).
  Каждая дейтаграмма рассылается на все конечные точки.
- Скан LAN-устройств в Settings (`Services/LanDeviceScanner`): кнопка
  «Сканировать LAN» → ping-sweep /24 подсетей активных IPv4-интерфейсов
  (64 потока, таймаут 350 мс) + таблица ARP через `GetIpNetTable`
  (устройства без ответа на ICMP видны по ARP) + обратный DNS с таймаутом
  450 мс; список `IP / имя / MAC / интерфейс`, клик по строке подставляет IP
  в «Адрес получателя». Проверено: телефон `192.168.31.31` найден за ~2.3 с.
- VLC (ПК): `vlc udp://@:42000`. VLC (Android): «Новый поток» →
  `udp://@:42000` — **без IP ПК в адресе**: `@` перед адресом заставляет VLC
  привязать сокет к этому адресу, а IP ПК телефону не принадлежит → ошибка
  «некоторые медиафайлы не могут быть воспроизведены». `@:42000` = слушать
  все интерфейсы. Если broadcast не доходит — указать в Settings IP телефона
  (unicast). При первом включении Windows Firewall может запросить доступ
  для ComChat (разрешить для частных/доменных сетей).
- Проверено: `h264_nvenc` → `LanMpegTsPublisher` → UDP loopback → захват
  дейтаграмм → демукс/декод FFmpeg: 88/88 пакетов, 119 дейтаграмм,
  все дейтаграммы кратны 188 байт с sync 0x47, H.264 320x240 (PASS).

### 6. Рендер и отладка
- Все видеовыходы — событийный рендер: `FrameReady` (локальный/UDP-декодер) или
  `PacketReceived` (приём на странице) → коалесинг →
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
   
- [x] UDP LAN транспорт закодированного H.264 (Annex-B, фрагментация по MTU,
   переиспользуемые буферы, сырой Socket, восстановление по `FrameId`/`PacketLost`).
- [x] GUI-страница «UDP Video»: приём H.264 → `LowLatencyH264Decoder` → `WriteableBitmap`.
- [x] Доп. LAN-трансляция для VLC (MPEG-TS over UDP, `udp://@:42000`):
    `LanMpegTsPublisher` (avformat "mpegts" + кастомный AVIO write-callback
    прямо в UDP-сокет, 7 TS-пакетов в дейтаграмме, `avio_flush` на кадр,
    PTS/DTS 90 кГц), включение/выключение на лету, адресация broadcast/unicast,
    сохранение настроек в `%LocalAppData%\ComChat\settings.json`.
- [x] Скан LAN-устройств в Settings (`LanDeviceScanner`: ping-sweep /24 +
    таблица ARP + обратный DNS) — выбор IP-получателя кликом по списку.
- [x] Диагностика: crashlog.txt, необработанные исключения, статистические строки,
   приоритет процесса Normal.
   
- [x] Сборка: self-contained single-file (`PublishSingleFile`, `SelfContained`),
    выход `bin/Debug/net8.0-windows8.0/win-x64`.

### Известные ограничения / направление дальше
- UDP без надёжной доставки: потеря фрагмента/пакета отбрасывает закодированный
  пакет, декодер ждёт следующий keyframe (GOP = 1 с, т.е. до ~1 с артефактов
  нет — кадр просто замирает до IDR). Возможен запрос keyframe по обратному каналу.
- UDP-пакеты разных access unit не должны перемешиваться (приёмник считает
  порядок `FrameId` монотонным); на LAN дейтаграммы идут по порядку.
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