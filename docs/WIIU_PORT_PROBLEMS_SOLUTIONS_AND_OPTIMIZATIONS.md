# Полная инженерная база знаний порта Unity-игры на Nintendo Wii U: Проблемы, Решения и Все Оптимизации

> **Базовый проект**: порт **Slime Rancher v1.2.2** (`Unity 2017.1.3f1 -> Unity 5.6.5p4 Wii U`, `TitleID: 0005000021000002`, `WUP-P-SLIM`, версии `v1` – `v40`).  
> **Назначение документа**: исчерпывающий практический справочник для переноса на другие порты Unity (и 3D-игр в целом) под реальную консоль **Nintendo Wii U (stock GPU 550 МГц, 1 ГБ MEM2, 32 МБ MEM1)**. Содержит **все встреченные проблемы с точными причинами и решениями**, а также **полный каталог всех применённых и включённых оптимизаций** по каждому слою (RPX, Mono AOT, C#, PhysX, Core 2 SIMD, Latte GPU/шейдеры, ассеты/PVS/VBO, AX DSP аудио, UI, GamePad DRC, память и загрузка).

---

## Оглавление

1. [Аппаратная архитектура Wii U и границы `Unity-master.rpx`](#1-аппаратная-архитектура-wii-u-и-границы-unity-masterrpx)
2. [Все проблемы и их проверенные решения (каталог граблей `v1`–`v40`)](#2-все-проблемы-и-их-проверенные-решения-каталог-граблей-v1v40)
   - [2.1. Сборка, Mono Full-AOT, совместимость Unity, Cafe OS и WUP](#21-сборка-mono-full-aot-совместимость-unity-cafe-os-и-wup)
   - [2.2. Физика PhysX, Cemu vs реальная Wii U и геймплейные баги](#22-физика-physx-cemu-vs-реальная-wii-u-и-геймплейные-баги)
   - [2.3. Графика, шейдеры Latte R600, текстуры, MEM1 eDRAM и камеры](#23-графика-шейдеры-latte-r600-текстуры-mem1-edram-и-камеры)
   - [2.4. Ввод, контроллеры, UI, SWKBD и второй экран Wii U GamePad (DRC)](#24-ввод-контроллеры-ui-swkbd-и-второй-экран-wii-u-gamepad-drc)
   - [2.5. Аудио (AX DSP, GamePad DRC, музыка при загрузке)](#25-аудио-ax-dsp-gamepad-drc-музыка-при-загрузке)
   - [2.6. Память (OOM), фризы, GC и ловушка тестирования в Cemu](#26-память-oom-фризы-gc-и-ловушка-тестирования-в-cemu)
3. [Полный каталог всех оптимизаций порта (что сделано и что включено)](#3-полный-каталог-всех-оптимизаций-порта-что-сделано-и-что-включено)
   - [3.1. Аппаратное аудио на 120 МГц AX DSP (`GCADPCM`)](#31-аппаратное-аудио-на-120-мгц-ax-dsp-gcadpcm)
   - [3.2. Нативный C/PPC плагин (`slime_wiiu.rpl`), Core 2 Paired Singles SIMD и Zero-Stall профилировщик](#32-нативный-cppc-плагин-slime_wiiurpl-core-2-paired-singles-simd-и-zero-stall-профилировщик)
   - [3.3. Офлайн-оптимизация геометрии, VBO, PVS v2, коллайдеров и текстур](#33-офлайн-оптимизация-геометрии-vbo-pvs-v2-коллайдеров-и-текстур)
   - [3.4. Оптимизации GPU Latte (R600/TeraScale 2), шейдеров, Hi-Z, GrabPass и AMD CAS DRS](#34-оптимизации-gpu-latte-r600terasecale-2-шейдеров-hi-z-grabpass-и-amd-cas-drs)
   - [3.5. Оптимизации CPU Core 1 (Mono AOT, алгоритмы, куллеры и пространственный менеджмент)](#35-оптимизации-cpu-core-1-mono-aot-алгоритмы-куллеры-и-пространственный-менеджмент)
   - [3.6. Таблица частот (тайм-слайсинг и троттлинг без ухудшения геймплея)](#36-таблица-частот-тайм-слайсинг-и-троттлинг-без-ухудшения-геймплея)
   - [3.7. Zero-GC оптимизации и управление Boehm Heap](#37-zero-gc-оптимизации-и-управление-boehm-heap)
   - [3.8. Ускорение холодного старта и загрузки сцен](#38-ускорение-холодного-старта-и-загрузки-сцен)
   - [3.9. Оптимизации UI (uGUI) и режима двух экранов (TV + GamePad)](#39-оптимизации-ui-ugui-и-режима-двух-экранов-tv--gamepad)
   - [3.10. Включённые системные флаги, настройки качества и параметры движка](#310-включённые-системные-флаги-настройки-качества-и-параметры-движка)
4. [Эволюция производительности и финальные метрики (`v34` -> `v40`)](#4-эволюция-производительности-и-финальные-метрики-v34---v40)
5. [Универсальный чеклист переноса на новый Unity-порт для Wii U](#5-универсальный-чеклист-переноса-на-новый-unity-порт-для-wii-u)

---

## 1. Аппаратная архитектура Wii U и границы `Unity-master.rpx`

| Подсистема | Характеристики Wii U (stock) | Практические лимиты и бюджет под стабильные 30 FPS (≤33.3 мс) |
|---|---|---|
| **CPU (IBM Espresso)** | 3× PowerPC 750CL @ **1.24 ГГц**, строго **in-order**, 2-way superscalar, **Paired Singles SIMD** (2× `float32`/такт) | Нет out-of-order исполнения — промахи кэша, виртуальные вызовы, Mono icalls и ветвления очень дороги. Максимальный выигрыш дают `dcbt` prefetch, Paired Singles (`-Wa,-m750cl`), скалярная математика и перенос горячих циклов в C. |
| **Кэши CPU** | L1: 32 КБ I + 32 КБ D на ядро; **частные L2**: Core 0 = **512 КБ**, Core 1 = **2 МБ**, Core 2 = **512 КБ** | Core 1 (2 МБ L2) — главный поток Unity/Mono/PhysX; Core 2 (512 КБ L2) — выделенный нативный SIMD-воркер с компактными массивами (≤256 КБ); Core 0 (512 КБ L2) — GX2 Worker + Cafe OS + низкоприоритетный I/O-логгер. |
| **GPU (AMD Latte / TeraScale 2)** | **550 МГц** stock (320 VLIW5 ALU, 16 TMU, 8 ROP) | Главные узкие места: **TMU** (выборки текстур/трипланарка), **ROP/fillrate** (овердроу, `discard`, `GrabPass`), **Command Processor** (число draw calls). Цель: ≤280–350 draw calls/кадр, Early-Z/Hi-Z включён (`KILL_ENABLE=0`). |
| **MEM1 (eDRAM)** | **32 МБ** сверхбыстрой памяти (~50+ ГБ/с) для GPU | Здесь живут бэкбуферы TV (`1280×720`), DRC (`854×480`), Depth/Hi-Z и активные RenderTarget. Любой `GrabPass` вызывает слив eDRAM -> MEM2. Нельзя держать одновременно несколько тяжёлых RT поверх DRS. |
| **MEM2 (DDR3 Unified)** | **1 ГБ** игре (пропускная способность **12.8 ГБ/с** на всё) | На реальной Wii U с Aroma/ОС доступно ~849 МБ (`Rsv + GC + max_codesize ≤ ~825 МБ`). Для `Slime Rancher`: `max_codesize = 0x09400000` (148 МБ), `Rsv ≈ 535–555 МБ`. |
| **Audio DSP (AX)** | Отдельный **120 МГц DSP**, аппаратный **GCADPCM** (сжатие 3.5×) | Программный FMOD Vorbis съедает Core 1/Core 2. Перевод 100% звуков в `GCADPCM` (`FMOD_HARDWARE`) разгружает CPU почти до **0%** и освобождает Core 2 целиком. |

### Карта потоков и ограничения `Unity-master.rpx` (Unity 5.6.5p4 / `cafe_master_WiiU`)
- **Core 0**: системные службы Cafe OS, `UnityGfxDeviceWorker` (GX2), `SlimeLogWriter` (приоритет 28). Игре доступно ~30–50% Core 0 — нельзя его блокировать.
- **Core 1**: Unity Main Thread, Mono Full-AOT, PhysX 3.3, рендер-куллинг, uGUI.
- **Core 2**: `AxTunnel` (приоритет 1), FMOD mixer/stream (почти пустые при `GCADPCM`), наш воркер `SlimeSpatialC2` (приоритет 20 — строго ниже `AxTunnel`).
- **Что НЕ поддерживается в `Unity-master.rpx` (не тратить время в новых портах)**:
  - `graphicsJobs` / многопоточная запись command list;
  - `Graphics.DrawMeshInstanced`;
  - пользовательские GX2 Display Lists из C#;
  - многопоточный PhysX (симуляция однопоточна на Core 1);
  - `gl_FrontFacing` в пиксельных шейдерах (ломает r600/Latte компилятор);
  - `UnityEngine.Cursor.lockState` (`WiiUScreenManager::GetLockCursor` заглушен и всегда возвращает `None`);
  - `Display.RelativeMouseAt` (всегда возвращает `Vector3.zero`);
  - `System.IO.File.Copy` / `File.Move` на `/$SAVE` (возвращают Win32 error 50).

---

## 2. Все проблемы и их проверенные решения (каталог граблей `v1`–`v40`)

### 2.1. Сборка, Mono Full-AOT, совместимость Unity, Cafe OS и WUP

| # | Проблема / Симптом | Коренная причина | Проверенное решение |
|---|---|---|---|
| **1** | Ошибки линковки/отсутствия API при переносе игры с Unity 2017.1 на движок 5.6.5p4 | В 5.6.5p4 отсутствуют `System.IO.InvalidDataException`, `UnityEngine.Analytics`, `UnityEngine.ScreenCapture`, `System.Web.Services` (`MantisConnect`), а также PC-плагины (Steam, Discord, GifRecorder, InControlNative, XInput). | IL-перезапись в [`RewriteSlimeWiiU.cs`](../tools/slime-compat/RewriteSlimeWiiU.cs): замена `InvalidDataException -> IOException`, локальная заглушка `Analytics` (`UnsupportedPlatform=7`), no-op `ScreenCapture`, вырезание `MantisConnect`/`System.Web.Services`, обнуление Steam/Discord/GifRecorder/NativeInput/XInput, `Environment.ProcessorCount -> SystemInfo.processorCount`. |
| **2** | Ловушка IMT / нехватка трамплинов в Mono Full-AOT (`mscorlib_dll.rpl`) | В жёстком Full-AOT без JIT вызовы generic virtual/interface методов падают на IMT, а штатных 1024/128 трамплинов не хватает на крупную игру (`50 717` методов). | 1) Расширение `mscorlib_dll.rpl` до `4096` specific / `4096` rgctx / `4096` imt трамплинов (`build_slime_aot.py`). 2) Автоматический девиртуализатор `DevirtualizeGenericVirtualCalls` в `RewriteSlimeWiiU.cs`. 3) Штамповка MVID/версий/токенов BCL5+Unity3 под целевую игру. |
| **3** | Краши и битые таблицы исключений при клонировании C#-хелперов в `Assembly-CSharp.dll` | Упрощённый клонировщик типов `CloneHelperType` + Mono AOT v67 на PPC некорректно пересобирают EH-блоки и перекрёстные ссылки между инжектированными типами. | **Жёсткое правило** для `SlimeWiiUHelper.cs`: **ноль** `try/catch/finally/foreach/using/lock` внутри файла и **ноль** прямых вызовов между хелпер-классами (связь между компонентами — через `Type.GetType` + `AddComponent` + `SendMessage`). |
| **4** | Ошибки сохранения / потери сейвов на `/$SAVE` (Win32 error 50, несохранённые данные после перезагрузки) | 1) Cafe OS `/$SAVE` возвращает ошибку 50 на `File.Copy`/`File.Move`. 2) `Directory.CreateDirectory` падает, если каталог уже существует. 3) Без `SaveCommand.FlushQuota()` данные остаются в кэше квоты и не коммитятся на NAND. 4) При пакетном удалении (`DeleteGamesData`) троттлинг пропускал флаши №2..N. | 1) Перенаправление всех `File.Copy`/`File.Move` на чистый `FileStream`-копировщик (`WiiUFileOps.SafeCopyFile/Move`). 2) Обёртка `WiiUIO.SafeCreateDirectory` с проверкой `Directory.Exists`. 3) Хук `FileStorageProvider.Flush()`, `StoreGameData`, `DeleteGameData` и безусловный `FlushQuota(FSRetFlag.All)` в конце `DeleteGamesData` и при сохранении конфигов. |
| **5** | Ошибка NUSspli / MCP «file might be corrupted» при установке WUP на реальную Wii U | Использование тестового ключа из `nuspacker-master/encryptKeyWith` вместо настоящего Wii U Common Key; переполнение `max_codesize`; мусорные файлы macOS `._*` на FAT32 SD-карте. | В [`pack_slime_wiiu_console.py`](../tools/pack_slime_wiiu_console.py): чтение реального ключа строго из `otp.bin[0xE0:0xF0]` (без вывода в логи!), `cos.xml` `max_codesize = 0x09400000`, независимая криптопроверка расшифровкой (AES-CBC + TMD + H0–H3 + FST + побайтовая сверка), а при копировании на SD — `dot_clean -m`, удаление `._*` и полная SHA-256 сверка 100% файлов. |

---

### 2.2. Физика PhysX, Cemu vs реальная Wii U и геймплейные баги

| # | Проблема / Симптом | Коренная причина | Проверенное решение |
|---|---|---|---|
| **6** | Игрок проваливается сквозь пол через ~3.5 с в Cemu 2.6, но при фиксе падает FPS на реальной Wii U | В **Cemu 2.6** баг PPC-рекомпилятора ломает инкрементальное перестроение PhysX `SqAABBTree` BVH. Замена на `BucketPruner` чинит Cemu, но на реальной Wii U линейный скан по 26 050 коллайдерам в **10× медленнее**! | Строгое разведение двух RPX в [`patch_slime_rpx.py`](../tools/patch_slime_rpx.py) и [`build_slime_title.py`](../tools/build_slime_title.py): `Unity-master.rpx` (нативный `SqAABBTree`) идёт строго на реальную Wii U (`title/code/` и WUP), а `Unity-master-cemu.rpx` (`--cemu-bucket-pruner`) — строго в `Cemu/mlc01`. |
| **7** | «Спираль смерти» PhysX в тяжёлых зонах (`F = 12.8..23.4 мс`, `2.0t/кадр`) | При штатном `Time.maximumDeltaTime = 0.068f` любая просадка кадра >33.3 мс вызывает 2 тика физики в следующем кадре, что ещё сильнее замедляет кадр. | `Time.maximumDeltaTime = 0.035f` (жёстко `≤ 1.0` тика/кадр) + динамический регулятор физики **40 <-> 35 <-> 30 Гц** с жёстким нижним полом **30 Гц** в мире (ниже 30 Гц ломаются прыжки и гравитация; `20 Гц` допустимо только на диораме `MainMenu`). |
| **8** | Лужа-слаймы и огненные слаймы (`PuddleSlimeScoot`) двигаются рывками вместо плавного скольжения | Троттлинг `SlimeSubbehaviourPlexer` до 15 Гц применял импульсы через кадр против высокого сопротивления воды (`drag`), создавая заметные подёргивания. | Исключить слаймов с `PuddleSlimeScoot` на дистанции `≤ 24 м` из 15 Гц троттлинга в `ShouldSkipSlimePlexer`. |
| **9** | Анимация открытия сокровищниц (`TreasurePod`) не срабатывает или срабатывает с задержкой после выброса лута | Агрессивное усыпление `TreasurePod.enabled = false` и его `Animator` в `OnTreasurePodAwake` блокировало запуск клипа открытия. | Не отключать `TreasurePod.enabled` и `Animator` сокровищниц (`TreasurePod.Update()` и так выходит за 3 IL-инструкции при `!forceUpdate`, `<0.01 мс`). |
| **10** | Дыры и провалы в горах/скалах после упрощения коллайдеров | Децимация или примитивизация невыпуклых `MeshCollider` ландшафта/скал/навесов искажает геометрию столкновений. | Примитивизировать (`SphereCollider`/`BoxCollider`) **только** выпуклые пропы/камни/кусты/столбы; все горы, скалы, насыпи и навесы оставлять нетронутыми. |
| **11** | Домашние слаймы и куры на ранчо исчезали при включении лимита мобов | Ограничение `cullSlimesLimit`/`cullAnimalsLimit` применялось глобально на все `CellDirector`, включая ранчо. | Всегда проверять `!cd.isRanch` — на ранчо и его расширениях куллинг акторов запрещён. |
| **12** | Просадки FPS в Капсулах-сокровищницах (Vault 1/3/2) и в зоне охотничьих слаймов Мшистого покрова | 1) В Vault спавнятся 70+ динамических `PooledSceneParticle` + десятки `GOLD_PLORT`/`GOLD_SLIME` со `Sparkles`, не попавшие в стартовый скан. 2) `CameraFacingBillboard.FaceCamera()` вызывал `Camera.main` 100+ раз/кадр + дублировался на `WeaponCamera`. 3) Дикие охотничьи слаймы вызывали `Material.set_shader()` каждый кадр при стелсе. | 1) Хук `PooledSceneParticle.InitParticle()` -> `RegisterPooledParticles` (`maxParticles <= 14`, куллинг `24 м`). 2) Лимит `Sparkles <= 4` на `GOLD_PLORT`/`GOLD_SLIME` + компактификация мёртвых слотов массива частиц. 3) `CameraFacingBillboard.FaceCamera()` -> `FaceMainCameraCached` (кэш `Camera.main` 1 раз/кадр). 4) Dirty-check `SlimeShaders/ShaderOpacityAdjuster.SetOpacity` (-99% переключений шейдеров). |

---

### 2.3. Графика, шейдеры Latte R600, текстуры, MEM1 eDRAM и камеры

| # | Проблема / Симптом | Коренная причина | Проверенное решение |
|---|---|---|---|
| **13** | Чёрный экран в `MainMenu` через ~2.5 с (пока не нажмёшь кнопку) | `WiiUAMDCAS` (DRS) переключал `Tier 0 -> 1` и вешал RT-блит на `FPSCamera` в `MainMenu`, конфликтуя с рендер-пассом меню. | Никогда не прикреплять `WiiUAMDCAS` в `MainMenu` (меню и так работает в нативных `1280×720` 30 FPS при `12.5 мс`). |
| **14** | Чёрный фон за экраном Достижений (`AchievementsUI`) и Педии (`PediaUI`) | Отключение 3D-камеры ради экономии FPS очищало экран в чёрный вместо замороженного кадра игры. | Перед паузой 3D-камеры снимать 1 кадр (`_fpsCam` + `_wpnCam`) в `RenderTexture(1024, 576)` и показывать на `WiiUFrozenBgCanvas` (`sortingOrder = -10`), освобождая RT при закрытии окна. |
| **15** | Полностью пустая карта мира (`MapUI`) после оптимизации UI-масок | Все 4 кастомных шейдера `SR/UI/Map*` проверяют аппаратный stencil (`ref=1, comp=LEqual`). Замена `Viewport` `Mask -> RectMask2D` отключала запись в stencil. | Никогда не конвертировать `Mask` внутри `MapUI` (`if (!(ui is MapUI))`). |
| **16** | Вылет/чёрный экран в доме (`RanchHouseUI`), чате (`RancherChatUI`) и при сне (`SleepUntilMorning`) | Одновременные `WiiUAMDCAS` RT + `BeatrixCamera` (960×540) + `ForceStencilClear` переполняли 32 МБ MEM1 eDRAM; при сне `Time.timeScale == 0` иногда застревал из-за лишнего паузера; `SaveGameAndFlush()` без `GC.Collect()` ловил OOM. | В `RefreshOverlayPauseState()` приостанавливать `WiiUAMDCAS` (освобождает RT в MEM1) на время `RanchHouseUI`, `RancherChatUI`, `Sleep`, `CreditsUI` и паузных меню; перед `SaveAllNow()` вызывать `GC.Collect()`; добавить watchdog восстановления `Time.timeScale = 1` во время быстрого сна. |
| **17** | `[UnityErr] Releasing render texture that is set as Camera.targetTexture` при выходе в меню | Отключённые камеры (`HeldCamera`, `BeatrixCamera`) всё ещё ссылались на сценные RT при `SceneManager.LoadScene`. | `DetachSceneCameras()` через `Resources.FindObjectsOfTypeAll<Camera>()` с обнулением `targetTexture = null` перед любым `LoadScene*`. |
| **18** | Кислотные зелёно-красные пятна на деревянных перилах (`objWoodKit01`) на средней дистанции | Стандартный `PIL.Image.resize(..., LANCZOS)` премультиплицирует RGB на Alpha и делит обратно; у текстур с картой гладкости в Alpha (`mean_A = 6.6/255`) мипы 1–2 взрываются шумом. | `_resize_rgba_straight()` в [`convert_slime_assets.py`](../tools/convert_slime_assets.py) — строго раздельное масштабирование каналов RGB и Alpha. |
| **19** | Огромные цветные пятна слизи на земле от Projector-декалей (`SR/Slime/Splat`) | 1) Статический батчинг убирал тангенты (`T = 0` -> `inversesqrt(0)` -> `NaN`). 2) Мипмаппинг Clamp-текстуры декали размазывал ненулевую альфу на крайние пиксели мипов 5–8. | 1) В VS (`# --- V0`): при `dot(T,T) < 1e-6` синтезировать ортонормальный тангент из нормали. 2) В PS (`# --- 0a-splat`): ранний `discard` вне `[0.002, 0.998]` и выборка строго `textureLod(_Decal, uv, 0.0)`. 3) Исключить `splat`/`decal` из генерации мипов. |
| **20** | Жёсткие швы/полосы на скалах при оптимизации трипланарного шейдера | Одноосевой хак (`wiiu_dom_uv`) ломает плавный переход между гранями. | Сохранять честный 3-осевой бленд, а ускорение получать за счёт удаления мёртвых выборок (`_TopperDetailTex`), ранних веток (`_UseMeshUVs`/`_Topper`) и плавного дистанционного fade для `_Depth` (25–42 м) и `SandSea` (55–65 м). |
| **21** | Краш GX2 / Cemu `LatteTextureLoader` (`SIGBUS`) при создании `RenderTexture(854, 480)` | Ширина `854` не кратна даже `4` (и тем более `64` для `GX2TileMode::Tiled2DThin1`), плюс чтение RT до первого рендера в него. | Создавать все `RenderTexture` строго с размерами, кратными **64×64** (`1024×576`, `1152×648`, `1280×720`), рендерить первичный кадр **до** включения камеры-блиттера и проверять `rt.IsCreated()`. |
| **22** | Сбой компиляции шейдеров и `masterTextureLimit` GX2-краши | 1) `gl_FrontFacing` не поддерживается r600/Latte. 2) Изменение `QualitySettings.masterTextureLimit` в рантайме перезагружает текстуры и валит GX2. 3) `RenderTexture.useMipMap = true` нестабилен на GX2. | 1) Удалять/переписывать `gl_FrontFacing`. 2) Навсегда заблокировать `masterTextureLimit = 0` и `pixelLightCount = 0`. 3) Отключать `RenderTexture.useMipMap` / `autoGenerateMips` через IL-патч `DisableRenderTextureMips`. |

---

### 2.4. Ввод, контроллеры, UI, SWKBD и второй экран Wii U GamePad (DRC)

| # | Проблема / Симптом | Коренная причина | Проверенное решение |
|---|---|---|---|
| **23** | Не работает поворот камеры правым стиком, не определяется Wii U Pro Controller | `Unity-master.rpx` заглушает `GetLockCursor()` -> `None`; `InControl` не знает Wii U драйвер и залипает на `[1]Wii U Pro Controller`. | Заменить `AddDeviceManager<UnityInputDeviceManager>` на собственный `WiiUInControlDevice` (опрос GamePad + Pro Controller на каналах `0..1` с векторным выбором стика), программно поддержать `vp_Utility.LockCursor` и вернуть `true` из `InputDirector.UsingGamepad()`. |
| **24** | Системная клавиатура Wii U (SWKBD) всплывает при наведении курсора или во время загрузки мира | Unity `InputField` активирует клавиатуру при `OnSelect` (`m_ShouldActivateNextUpdate = true`), даже без нажатия кнопки `A`/клика. | `WiiUInputFieldGate` сбрасывает `m_ShouldActivateNextUpdate` при `Awake`/`OnSelect`; перед загрузкой мира (`PrepareWorldLoad`) принудительно деактивируются и выключаются все `InputField`. |
| **25** | Жёсткие тормоза в `AchievementsUI` (`U2 = 23–40 мс`) | 57 карточек достижений содержат 57 stencil `Mask` (`StatusMask`). Наивная замена на 57 вложенных `RectMask2D` внутри `ScrollRect` заставляет `ClipperRegistry` в Unity 5.4 пересобирать все 57 клипперов каждый кадр! | Удалить и `Mask`, и `RectMask2D` на `StatusMask`, перевести дочерний бар в прямой `Image.Type.Filled` (`Horizontal`, `fillAmount = pct`), один раз вызвать `bar.Start()` для текста и отключить `StatusBar.Update()`. |
| **26** | Застревание D-pad навигации в `OptionsUI -> Другие` и срабатывание чужого чекбокса при клонировании `Toggle` | 1) Скрытый `BufferForGifToggle` оставался целью `selectOnDown` у `disableCameraBobToggle`. 2) `RemoveAllListeners()` у клонированного `Toggle` **не удаляет** persistent Inspector listeners (клик по новой галочке переключал `ToggleSprintHold`). | 1) Переназначить `Navigation.Mode.Explicit` по массиву реально видимых элементов (`selectOnLeft/Right = null` для слайдеров). 2) Для клонированного `Toggle` полностью заменить объект события: `toggle.onValueChanged = new Toggle.ToggleEvent();`, а затем добавить свой listener и удалить `XlateText`. |
| **27** | Чёрный экран GamePad (и вывод карты в угол TV) при реализации независимого экрана GamePad (`DisplayIndex.GamePad`) | 1) Патч `IsDRCBufferDisabled = 1` (`0x1027CEEE` в `Unity-master.rpx`) пропускал `cafe::InitRenderTargetsDRC()`, поэтому `screens[1].color == 0`: `SetupScreenForUse(1)` оставлял привязанным TV, а `DoneRender()` вызывал `GX2SetDRCEnable(0)`. 2) В `ScreenSpaceCamera` `GraphicRaycaster.sortOrderPriority` равен `int.MinValue`, поэтому Overlay `HudUI` перекрывал клики. 3) `Input.GetMouseButton(0)` от сенсора GamePad просачивался в `InControl.MouseBindingSource` (стрелял из вакпака и крутил камеру TV). | 1) Выставить `IsDRCBufferDisabled = 0` в `Unity-master.rpx`. 2) На время режима карты на GamePad: изолировать `MapUI` на слой `30` (включая маркеры после `RefreshMap()`), перевести Canvas в `ScreenSpaceCamera` на `_drcMapCam` (`targetTexture = null` в покое -> точный 1:1 сенсор `1280×720`), отключить чужие `GraphicRaycaster` и `Navigation` кнопок карты. 3) Блокировать `InControl.MouseBindingSource.GetValue/ButtonIsPressed` пока `_drcMapActive == true`. 4) Рендерить `MapUI` в `1024×576` RT по требованию (`3 Гц` покой / `15 Гц` тач) и блитить на Display 1 (`_drcPresentCam.targetDisplay = 1`, `CameraClearFlags.Nothing`, **без** `Graphics.SetRenderTarget(null)` в `OnPostRender`). |

---

### 2.5. Аудио (AX DSP, GamePad DRC, музыка при загрузке)

| # | Проблема / Симптом | Коренная причина | Проверенное решение |
|---|---|---|---|
| **28** | Полная тишина на Wii U GamePad после перевода звуков в аппаратный `GCADPCM` (`FMOD_HARDWARE`) | `AudioSourceOutput.SetMainAudioOutput(TV \| GamePad)` управляет только программным микшером (`FMOD_SOFTWARE`). Аппаратные голоса в `FMOD::ChannelWiiU::updateMix` (`0x0465cb70`) имеют `mControllerSpeaker = 0` и обходят микс на DRC через `beq 0x0465d2b4`. | Одноинструкционный патч в [`patch_slime_rpx.py`](../tools/patch_slime_rpx.py): **`0x0465D2AC: 41820008 -> 60000000` (`nop`)**. Все 100% аппаратных голосов AX DSP сразу играют на TV + GamePad. |
| **29** | Прекращение музыки меню при переходе на экран загрузки мира | 2-этапная очистка 3D-сцены `MainMenu` удаляла корневой `GameObject("SourcePool")`, в котором лежали активные `AudioSource` движка `SECTR_AudioSystem`. | В `_loadStage == 1` сохранять `rgo.name == "SourcePool" \|\| rgo.GetComponentInChildren<AudioSource>(true) != null` наряду с `FPSCamera` (`SECTR_AudioSystem` + `AudioListener`), обнуляя лишь `cullingMask` камеры. |
| **30** | Потеря аппаратного ускорения (`FMOD_HARDWARE`) из-за `m_LoadType = 1` | Скрипт кэширования аудио выставлял `m_LoadType = 1` (CompressedInMemory), что заставляло FMOD декодировать звук на CPU вместо аппаратного буфера AX DSP. | Для всех нестриминговых клипов `GCADPCM` жёстко держать `m_LoadType = 0` (`DecompressOnLoad` -> `FMOD_HARDWARE`) и `m_CompressionFormat = 8`, порог стриминга `128 КБ`. |
| **31** | Тормоза при загрузке и боях из-за спама 199× «Global max audio instances exceeded.» | Каждый `Debug.LogWarning` в Mono Full-AOT извлекает дорогой стектрейс + перегружает лог. | Вырезать вызов `LogWarning` в `SECTR_AudioSystem.Play` через IL, ограничить пул `MaxInstances <= 48`, `LowpassInstances <= 4` и отключить стектрейсы для `Log`/`Warning` (`Application.SetStackTraceLogType`). |

---

### 2.6. Память (OOM), фризы, GC и ловушка тестирования в Cemu

| # | Проблема / Симптом | Коренная причина | Проверенное решение |
|---|---|---|---|
| **32** | OOM-краш на реальной Wii U (`849 МБ`) на позднем сохранении (День 87–91, >3 500 акторов) или при перезагрузке мира | При загрузке мира в памяти одновременно держались 3D-ассеты `MainMenu` (~120–160 МБ) и `worldGenerated`, плюс спавнились тысячи диких слаймов во всех удалённых биомах. | 1) 2-этапный `FastLoadWorldScene`: сначала уничтожить 3D-корни `MainMenu` + `Resources.UnloadUnusedAssets()` + `GC.Collect()`, и только затем `LoadSceneAsync`. 2) В `SavedGame.PushActorData`: сохранять 100% ранчо/расширений, `<=70 м` от любого `LandPlot`, `<=120 м` от игрока, все игрушки/гордо/золотых слаймов/эхо, а удалённых диких мобов отсеивать (они сами респавнятся при входе в биом). 3) `ObjectPool.CreatePool` clamp (`0` в меню, `<=1` в мире). |
| **33** | Серии по 3–4 резких фриза (`116–162 мс`) каждые пару секунд при беге по миру | Периодический вызов `FindObjectsOfType<Canvas/ParticleSystem/Light>()` каждые 28 м пути сканировал ~25 000 объектов сцены `worldGenerated` на 1.24 ГГц PPC. | Одноразовая предрегистрация при загрузке мира через `Resources.FindObjectsOfTypeAll<T>()` с фильтром `go.scene.IsValid() && go.scene.buildIndex == 3` (покрывает и активные, и гибернированные сектора, не трогая префабы) + событийные хуки `LandPlot.Awake` и `Gadget.Awake` (0 вызовов `FindObjectsOfType` во время игры). |
| **34** | `Time.timeScale = 0` после загрузки мира | `Levels.isSpecial()` кэшировался по событию `SceneManager.activeSceneChanged`, которое вызывается *после* `Awake()` новой сцены. | Заменить на живую zero-GC проверку `SceneManager.GetActiveScene().buildIndex != 3`. |
| **35** | Ошибочные прогнозы FPS из-за «быстрого» Cemu на Apple Silicon и тестов на пустом сейве «День 7» | Apple Silicon быстрее Espresso CPU в `~2.6–3.2×`, а Vulkan GPU быстрее 550 МГц Latte в `~10×`, плюс пустой сейв не имеет нагрузки позднего ранчо. | 1) Все замеры проводить строго на тяжёлом сохранении (День 87–91). 2) Создать откалиброванную по реальным логам консоли (`mem=849MB`) модель [`tools/wiiu_perf_model.py`](../tools/wiiu_perf_model.py) с разделением фаз `F / U1 / U2 / R / GPU` и точностью ±1–2 FPS. 3) Добавить нативный симулятор нагрузки `SIM_WIIU=1` (активен только при `mem > 900 MB` + флаг-файл на SD Cemu) и 64-слотовый `WIIU_DIAG=1`. |

---

## 3. Полный каталог всех оптимизаций порта (что сделано и что включено)

Ниже перечислены **все** оптимизации, реально встроенные и включённые в `v40`, с указанием файлов, параметров и измеренного эффекта.

### 3.1. Аппаратное аудио на 120 МГц AX DSP (`GCADPCM`)
- **Инструменты**: [`tools/gcadpcm_enc.c`](../tools/gcadpcm_enc.c), [`tools/convert_slime_audio.py`](../tools/convert_slime_audio.py), [`tools/patch_slime_rpx.py`](../tools/patch_slime_rpx.py).
- **Что включено**:
  - Транскодирование **100% AudioClip (583/583)** в нативный аппаратный **GCADPCM** внутри FSB5 (`mode = 6`, `chunk = 7`, 2-байтный stereo interleave, `m_CompressionFormat = 8`, `m_LoadType = 0`).
  - Конвертация 432 коротких 3D SFX в **24 кГц Mono** (`6.31 МБ` резидентно в RAM), поднятие порога стриминга `16 КБ -> 128 КБ` (убирает I/O-фризы при SFX).
  - Настройка `AudioManager`: **32 реальных / 128 виртуальных голосов**.
  - Ограничение пула `SECTR_AudioSystem`: `MaxInstances <= 48` (было 256), `LowpassInstances <= 4` (было 1024), отключение дорогой аудио-окклюзии (`AudioNoOcc`).
  - Патч RPX `0x0465D2AC -> nop` для одновременного аппаратного микса AX DSP на TV и GamePad.

### 3.2. Нативный C/PPC плагин (`slime_wiiu.rpl`), Core 2 Paired Singles SIMD и Zero-Stall профилировщик
- **Инструменты**: [`tools/native-plugins/slime_wiiu.c`](../tools/native-plugins/slime_wiiu.c), [`tools/native-plugins/exports.def`](../tools/native-plugins/exports.def) (39 экспортов), сборка `-Wa,-m750cl`.
- **Что включено**:
  1. **Фоновый воркер `SlimeSpatialC2` на Core 2** (приоритет `20`, строго ниже `AxTunnel`):
     - Асинхронный расчёт дистанций/frustum/гистерезиса до 512 акторов с использованием **Espresso Paired Singles SIMD** (`psq_l`, `ps_sub`, `ps_mul`, `ps_madd`, `ps_sum0`), аппаратного `frsqrte` + 2 шага Ньютона-Рафсона (`ppc_rsqrtf`) и кэш-предвыбора **`dcbt`** (под 32-байтные кэш-линии L1/L2).
     - Передача данных из C# за **1 P/Invoke** через закреплённые `GCHandle` буферы (`WiiU_SpatialSetBulk` + `WiiU_SpatialPollAll`, двойная буферизация без блокировок).
     - **Важно по PPC inline asm**: для `psq_l`/`psq_st` всегда использовать ограничение `"b"` (регистры `r1..r31`), **никогда** `"r"` (чтобы GCC не подставил `r0` -> DSI-краш).
  2. **Аппаратный Zero-Stall профилировщик и телеметрия**:
     - Таймеры на `OSGetSystemTime()` (~5 нс, 0 аллокаций) по фазам: `F` (FixedUpdate/PhysX), `U1` (Update/Anim), `U2` (`U2l` LateUpdate + `U2c` Canvas/GPU wait), `R` (`Rc` cull + `Rd` draw + `Rcas` CAS + `Rw` доп. камеры), `W` (VSync wait), `gcKBs` по фазам, `pos` и `pvs`.
     - **Кольцевой буфер 32 КБ + поток `SlimeLogWriter` на Core 0** (приоритет 28): `WiiU_LogLine` никогда не делает SD I/O на Core 1, а копирует в кольцо под `OSFastMutex_TryLock` (<1 мкс) и сбрасывает на `/vol/external01/slime_wiiu.log` пачками раз в 2 с.
  3. **Опциональный 64-слотовый `WIIU_DIAG=1` профайлер**: при сборке с `WIIU_DIAG=1` оборачивает 60 горячих C#-методов (`Update`/`FixedUpdate`/`LateUpdate`) аппаратными тиками с 0% накладных расходов в продакшене.

### 3.3. Офлайн-оптимизация геометрии, VBO, PVS v2, коллайдеров и текстур
- **Инструменты**: [`tools/merge_static_meshes.py`](../tools/merge_static_meshes.py), [`tools/optimize_level3_world.py`](../tools/optimize_level3_world.py), [`tools/convert_slime_assets.py`](../tools/convert_slime_assets.py).
- **Что включено**:
  - **Глубокий статический батчинг сцены `level3`**: объединение террейна, скал, Desert/Oasis (`-335`), `Recolorizer` (`-564`), `GrassLOD`, `RuinArchLOD`, `IgnoreSectrBounds`, per-upgrade `ActivateOnProgressRange`, per-time-window `EnableOnlyDuringTimeWindow` (в т.ч. 986 MR гигантских деревьев Moss) -> **24 434 подмеша сжаты в 2 686 батчей (`-21 748` draw calls)**; в `MainMenu` **`342 -> 63` draws (`-81.6%`)**.
  - **Батчинг префабов (`sharedassets2.assets`)**: объединение статических частей `LandPlot` (загоны/огороды/силосы) и грядок (`patchOcaoca04`: `34 -> 6`), отключение **147** теневых `castShadows == 3` рендереров (тени выключены).
  - **Step 7 Prune мёртвых объектов**: удаление **70 436** осиротевших `GameObject`/`MeshFilter`/`MeshRenderer` после батчинга с проверкой PathID (ускоряет загрузку, экономит RAM и ускоряет поиск объектов).
  - **Сжатие VBO (`Float16`) + оптимизация кэша вершин (Tom Forsyth)**: 4-байтно выровненные `Float16` атрибуты (normal/UV/color) + переупорядочивание треугольников под 32-entry post-transform кэш для `level3` и **779** статических мешей (`sharedassets2`/`3`). Снижает трафик MEM2.
  - **Отключение GPU Skinning (`PlayerSettings.gpuSkinning = False`)**: перенос скиннинга на CPU убирает синхронные GX2 StreamOut MEM2-флаши (`DS StorageBuf: 3 -> 0`), снижает `BeginRP/f` на **-27%** (`22 -> 16`) и `Barriers/f` на **-28.6%** (`21 -> 15`).
  - **Dual-Volume Precomputed Visibility Set (`WPVS v2`, `StreamingAssets/wiiu_pvs.bin`)**: предпросчитанная 3D-матрица видимости (`4 029 КБ`, **2 455 / 2 455** батчей, `12 742` ячейки): Vol 0 Основной мир (`80×14×81`) + Vol 1 Стеклянная пустыня (`19×11×49`). Отсекает **>32% батчей** до GPU с ценой ~0.001 мс в C#.
  - **Упрощение выпуклых коллайдеров**: отключение недосягаемых `MeshCollider` верхних веток/листвы и замена выпуклых пропов на `SphereCollider`/`BoxCollider` (без изменения невыпуклого рельефа).
  - **Нативный C++ Layer Distance Culling (`Camera.layerCullDistances`, сферический)**: чистый визуальный декор без коллайдеров вынесен на отдельные слои: `L11` цветы (`36 м`), `L15` акторы (`70 м`), `L24` трава (`32 м`), `L25` декор/навесы (`75 м`), `L29` AirNet (`55 м`).
  - **Текстуры и мипмапы**: сжатие в аппаратные форматы Wii U (DXT1/DXT5/BC), честные straight-alpha мипмапы (`_resize_rgba_straight`), без мипов на Projector-масках.

### 3.4. Оптимизации GPU Latte (R600/TeraScale 2), шейдеров, Hi-Z, GrabPass и AMD CAS DRS
- **Инструменты**: [`tools/extract_slime_shaders.py`](../tools/extract_slime_shaders.py), [`tools/compile_slime_wiiu_shaders.py`](../tools/compile_slime_wiiu_shaders.py), [`aotbuild/shader-port/amdcas/luma_cas.frag`](../shaders/amdcas/luma_cas.frag).
- **Что включено** (2 821 PS + 965 VS + Luma CAS, `0` ошибок R600):
  - **Развёртка всех `while(true)` циклов ShaderForge** (47 PS + 19 VS): 4–8-октавный fBM с `uint`-делением переведён в развёрнутый 2-октавный `float` (`0` циклов).
  - **Оптимизация `SR/Paintlight/Triplanar Topper` (30/30)**: удаление 3 мёртвых выборок `_TopperDetailTex`, ранние ветки `_UseMeshUVs`/`_Topper`/`_TopperSpecular`, плавный дистанционный fade `_Depth`/`_TopperDepth` на `25–42 м` (`25–31 -> 5–12 TEX`), `SandSea` fade `55–65 м` (`16 -> 7 TEX`).
  - **Оптимизация `SR/Slime/Eyes*` и `SR/FX/OasisBubble Low`**: глоу глаз за веткой `_EnableGlow > 0.001`, `OasisBubble Low` `8 -> 4 TEX`.
  - **Восстановление аппаратного Early-Z / Hi-Z (`KILL_ENABLE = 0`)**: удалён мёртвый `discard;` в `SR/Actor/Recolor x8` (1 117 построек), поднят ранний `discard` в `Leaves Plane`, в `ZWrite Off` шейдерах (`Vac Cone`, `Tornado Low`) `discard` заменён на `alpha = 0.0`, пена в `Ocean Water Low` закрыта проверкой нормали.
  - **Полная ликвидация `GrabPass`**: замена `Vac Cone (Refract) -> SR/FX/Vac Cone` и `Dialogue ScreenBlur -> UI/Unlit/Transparent` (ноль сливов MEM1 eDRAM -> MEM2).
  - **Single-RT MEM1 `Luma-only 5-tap AMD CAS` + динамическое разрешение (DRS)** (`WiiUAMDCAS`):
    - 3 ступени: `Tier 0` = натив `1280×720` (0 МБ RT, 0 проходов CAS!) -> `Tier 1` = `1152×648` + CAS `0.70` -> `Tier 2` = `1024×576` + CAS `0.78` (жёсткий пол **576p**).
    - Используется **один** переиспользуемый RT в MEM1 (`0 МБ` на 720p, `4.5–5.7 МБ` на 576p/648p — экономия до `10.7 МБ` MEM1 против двойного буфера), кастомный 712-байтный R600-шейдер `Hidden/WiiU/AMDCASUpscale`.
    - Автопереключение по реальной нагрузке `workMs` (`>26.5 мс` вниз за `0.15–0.35 с`, `<19.5 мс` вверх через `5.0 с` — ноль пинг-понга).
  - **Динамический `farClipPlane` по плотности тумана**: `targetFar = clamp(2.1 / fogDensity, 120, 165)` (в Мшистом покрове и ночью автоматически поджимается до ~120 м без видимого pop-in -> `-30% R`), для `WeaponCamera` `farClipPlane <= 20f` (в 50× выше точность Z-буфера на вакпаке).
  - **Отключение тяжёлых PC пост-эффектов и дубликатов**: `SSAOPro`, `CameraMotionBlur`, `SENaturalBloomAndDirtyLens`, `Bloom`, `Antialiasing`, `EnableCameraDepthInForward`, `StylizedFog`, `allowMSAA = false`, `allowHDR = false`, `depthTextureMode = None`; в `MainMenu` отключён дубликат 15K-вершинного океана (`Fallthrough Net/ocean`), лишние LOD-слои облаков и неиспользуемая дочерняя камера.

### 3.5. Оптимизации CPU Core 1 (Mono AOT, алгоритмы, куллеры и пространственный менеджмент)
- **Инструменты**: [`tools/slime-compat/SlimeWiiUHelper.cs`](../tools/slime-compat/SlimeWiiUHelper.cs), [`tools/slime-compat/RewriteSlimeWiiU.cs`](../tools/slime-compat/RewriteSlimeWiiU.cs).
- **Что включено**:
  - **Скалярный Full-AOT `RubberBoneEffect`** (`BeginRubberSlime` + `StepRubberBone`): 2 чтения матриц + чистая скалярная FP-математика вместо 24–32 Unity C++ icalls на каждого слайма (`MainMenu U: -20..45 мс`, мир `-10..22 мс`).
  - **Замена `iTween` на `WiiUFastTween`**: zero-GC, zero-Hashtable, zero-FixedUpdate твиннер для `TweenUtil.ScaleIn/Out/To` с отсечкой микроколебаний `<0.002` (PhysX перестаёт перестраивать коллайдеры плодов каждый кадр).
  - **Замена Regex-парсера локализации на `WiiUFastLocalization`**: O(N) однопроходный парсер (~100× быстрее на PPC, экономит 3–4 с старта) + сравнение `CultureInfo.Name` вместо ссылочного равенства.
  - **Подстройка `LODGroup` + коллапс LOD2 при спавне** (`OnIdentifiableAwake`): переход `LOD0 -> LOD1` на ~14 м (слаймы) / ~20 м (ларго) / ~13 м (куры), `updateWhenOffscreen = false` на всех SMR, схлопывание далёкого `LOD2` `3 -> 1` материал, перевод не-игровых `Animator` с `AlwaysAnimate` на `CullUpdateTransforms`.
  - **Пространственные куллеры (0 runtime `FindObjectsOfType`)**:
    - **Акторы (Core 2 SIMD, 10 Гц)**: отключение только `Animator` и `RubberBoneEffect` за спиной или дальше `16 м` (`20 м` ларго) / на `LOD1+` — физика и AI на 100% работают.
    - **WorldSpace `Canvas` (~262 шт., ~4 Гц)**: отключение `GraphicRaycaster` навсегда + куллинг по дистанции (`24 м`, маркеты/биржа `38 м`) и за камерой.
    - **Мировые `ParticleSystem` (~1 022 шт., ~4 Гц)**: кап `maxParticles <= 20` (`<= 14` для `PooledSceneParticle`, `<= 4` для `GOLD_PLORT`/`GOLD_SLIME`), пауза симуляции + скрытие рендерера дальше `24 м` (пробуждение `<22 м`) или за камерой.
    - **Точечные источники света (~426 шт., ~4 Гц)**: куллинг `>22 м` или за камерой (пробуждение `<20 м`).
    - **Статические idle-пропы (`telepad`, `Teleport FX`, `techActivator`, `slimeDoor`, `gordo`, `PlortCollector`)**: сон `Animator` дальше `20 м` или за камерой, пробуждение `<15 м` (сокровищницы `TreasurePod` исключены!).
  - **Событийные и dirty-check замены горячих циклов**:
    - `DeactivateBasedOnGadgetMode`: переведён с покадрового `Update` 958 объектов на событие смены режима (`958 -> 0`).
    - `SafeSetActive` / `SafeSetEnabled` / `SafeSetDoorPosition` / `SafeSetUniformScale` / `SetGraphicColor` / `SetCrosshairScale` / `ShouldSkipOpacitySet`: исключают сотни пустых native icalls и перерисовок в кадр.
    - `ResourceCycle`: отключение покачивания плодов вдалеке (не будит до `1 956` `FixedJoint`/`Rigidbody`).
    - `IdHandler.__WiiUNoOpUpdate`, `SelectImageForAction.Update` (пустые/избыточные `Update`), `TrackContainedIdentifiables` (`TrackInt=false`), `ActorVortexer`/`ReverseGravityZone`/`WeaponVacuum.ConsumeLiquids`/`Tactus` ранний выход при пустых коллекциях.
    - `RegionLoader`: `LoadSize = (100, 115, 100)`, `WakeSize = (34, 48, 34)`, `UnloadBuffer = 0.25f` (25% гистерезис убирает пинг-понг границ и симуляцию далёких диких зон).
    - `CameraFacingBillboard.FaceCamera()` -> кэш `Camera.main` 1 раз/кадр + пропуск на вторичных камерах.

### 3.6. Таблица частот (тайм-слайсинг и троттлинг без ухудшения геймплея)

| Система / Метод | Штатная частота | Настроенная на Wii U | Условие сохранения 100% отзывчивости |
|---|---|---|---|
| **Физика мира (`Time.fixedDeltaTime`)** | 50 Гц (`0.02s`) | **30–40 Гц адаптивно** (пол **30 Гц**, `maxDt = 0.035s`) | Никогда ниже 30 Гц (`MainMenu`: 20 Гц) |
| **Core 2 Spatial Actor Culler** | — | **10 Гц** (каждый 3-й кадр) | Асинхронно на Core 2 |
| **PVS v2 (`UpdatePvs`)** | — | **7.5 Гц** (каждый 4-й кадр) | Мгновенно при смене ячейки |
| **World Cullers (Canvas/PS/Light/Props)** | — | **3.75 Гц** (каждый 8-й кадр) | Гистерезис `22/24 м` исключает мерцание |
| **`SlimeSubbehaviourPlexer` / `SlimeFace` / `SlimeSim`** | 30–50 Гц | Далёкие `>20–24 м`: **7.5–15 Гц** | Близкие и `PuddleSlimeScoot <= 24 м`: полная частота |
| **`RegionMember` / `SECTR LateUpdate` / `vp_FP` / `Ambiance`** | 30 Гц | **15 Гц** | Незаметно при 30 FPS |
| **`AmmoSlotUI.Update`** | 30 Гц | **10 Гц** | Мгновенный пропуск на любой клик/слот/вакпак/гаджет |
| **`HudUI` / `TotemLinker` / `RadSlimeExpand`** | 30 Гц | **6 Гц** | В `RadSlimeExpand` `dt` скомпенсирован `×5` |
| **`AmbianceZone` / `SECTR_AudioEnvironmentZone`** | 30 Гц | **7.5 Гц** | Плавный фейд 3 с — визуально/на слух 100% идентично |
| **`SiloSlotUI` / `FireColumn` / `Teleport` / `GordoEat`** | 30 Гц | **3–5 Гц** (`GordoEat`: куллинг `>22 м`) | Столкновения (`OnTriggerEnter`) работают на 100% |
| **`SpawnResource` / `GardenCountdownUI`** | 30 Гц | **2 Гц** | Таймеры роста измеряются минутами |
| **`Extractor` таймер** | 30 Гц | **1 Гц** + dirty-check минут | 0 аллокаций строк пока минута не сменилась |
| **GamePad DRC Map (`MapUI`)** | 30 Гц | **3 Гц** (покой) / **15 Гц** (касание + 0.6 с инерция) | Живой маркер игрока обновляется на 3.3 Гц |

### 3.7. Zero-GC оптимизации и управление Boehm Heap
- **Результат**: падение мусора на тяжёлом сохранении День 87–91 с **`+410..680 KB/s` до `+120..147 KB/s`** (более чем в **4×**), `0` пауз Boehm GC во время активного геймплея.
- **Что сделано**:
  - Устранение боксинга `enum` в Mono 2.6 (`EqualityComparer<T>.Default`): `LandPlot.HasUpgrade`, `SpawnResource.Update` (`Upgrades().Contains -> HasUpgrade`), `PlayerState.HasUpgrade`, `ToyProximityTrigger` (`List<Identifiable.Id>.Contains`).
  - Замена LINQ, `Dictionary.Values`, `Dictionary.Keys` и `new Predicate<T>()` на struct-перечислители (`Dictionary.Enumerator`) + статические переиспользуемые `List<T>`/`Dictionary<K,V>`: `CellDirector.Get` (8 мест), `LiquidSource.FixedUpdate` + `Buoyancy` (`SnapshotFloatingKeys` + `GetSharedVec3List`), `SECTR_Sector.GetContaining`, `RegionRegistry.GetContaining`, `FirestormActivator`, `PhaseSiteDirector`, `SlimeSpawner`/`AnimalSpawner`, `GadgetDirector`, `ApplySlimeFaceMats`, `ZeroGcRemoveNullGameObjects`, `PhysicsUtil.RadiusOfObject`, `SRBehaviour.PlayFX`.
  - Ранний выход по `relativeVelocity.sqrMagnitude` **до** обращения к `Collision.contacts` (убирает `150–350 KB/s` `ContactPoint[]` в `SlimeAudio`, `SplatOnImpact`, `SlimeHover`).
  - Удаление `Log.Debug("Ran out of items in pool.", new object[]{...})` из `ObjectPool.Spawn`.
  - Паузные ранние выходы (`ShouldRunUnpaused`) для `PlortCollector`, `ReverseGravityZone`, `ExchangeClockUI`, `QuicksilverEnergyGeneratorClockUI`, `RadarPanelUI` и `ShouldRunMapScroll(delta)` (убирает `+200–350 KB/s` на паузе).
  - **Управление кучей Boehm**: разовое предрасширение на `+16 МБ` после загрузки мира (`[WiiUGC]`), оппортунистический `GC.Collect()` **только на паузе** (не чаще раза в 15 с при `GC > 42 МБ`) или перед `SaveAllNow()`/`Quit`, аварийный порог `>180 МБ`, освобождение всех статических кэшей в `ClearSceneCaches()` при смене сцены, увеличение периода фонового автосейва `SAVE_PERIOD: 300с -> 900с` (выход/сон/смерть сохраняют мгновенно).

### 3.8. Ускорение холодного старта и загрузки сцен
- `Application.backgroundLoadingPriority = ThreadPriority.High` во время старта и загрузки мира (возвращается в `BelowNormal` в живой сцене).
- Сокращение заставки `CompanyLogoScene` с `5.5 с` до `0.75 с`.
- `OptionsV10` сразу инициализируется в нативные дефолты Wii U (`1280×720`, `Textures=HIGH`, `Shadows=NONE`, `Water=LOW`, `Lighting=LOW`) — исключает тройную перезагрузку `800×600 -> masterTextureLimit 0->1->0` и 11–18 лишних `QualitySettings.SetQualityLevel`.
- `ObjectPool.CreatePool` clamp (`0` в меню — пропускает 6 444 неиспользуемых объектов пустыни, экономит 15–20 с старта; `<= 1` в мире).
- `FastLoadWorldScene` + `PrepareWorldLoad`: 30 Гц (`vSyncCount = 2`), изоляция анимированных элементов `LoadingUI` (`Happy Slime`, `AutoSaveAnim`) в дочерние `Canvas` (убирает пересборку `TextMeshProUGUI` -> `U2` загрузки падает с **`13.7 мс @ 60 Гц` до `1.0 мс @ 30 Гц`**), выгрузка 3D-сцены `MainMenu` при сохранении музыки (`SourcePool` + `FPSCamera`), быстрая 2-проходная инициализация `InitPvs` (`Buffer.BlockCopy` + словарь `InstanceID -> batchId`, 0 аллокаций строк).

### 3.9. Оптимизации UI (uGUI) и режима двух экранов (TV + GamePad)
- Конвертация `Mask -> RectMask2D` в `OptionsUI`, `LoadGameUI`, `NewGameUI`, `PediaUI` и `BaseUI` (всегда пропуская `Image.Type.Filled` и `MapUI`).
- Изоляция анимированных частей HUD (`Ammo Slots`, `MailIcon`, `Crosshair`) в отдельные дочерние `Canvas` (аниматоры больше не пересобирают весь HUD-канвас каждый кадр).
- Пропуск `SRStandaloneInputModule.ProcessMouseEvent` (`ShouldProcessMouse`) при отсутствии касаний/мыши (убирает 93-графический `RaycastAll` каждый кадр).
- Отключение `HeldCamera`, когда вакпак ничего не держит или открыт оверлей.
- Пауза 3D-камер под полноэкранными меню (`MapUI`, `CreditsUI` -> `cullingMask = 0`; `AchievementsUI`, `PediaUI` -> замороженный снимок 3D).
- Консольная очистка `OptionsUI` и `PauseMenu` (скрыты нерабочие на консоли вкладки Video/Keyboard, GIF, Disable Gamepad, Overscan, Screenshot, Bug Report).
- Режим живой карты на Wii U GamePad (`v40`): рендер-по-требованию (`3/15 Гц`) в `1024×576` RT + `WiiUDrcBlit` (0.05 мс GPU) + `UpdateUIMaterialUnscaledTime` только на кадрах рендера + 100% изоляция сенсора от TV-геймплея.

### 3.10. Включённые системные флаги, настройки качества и параметры движка
```text
Экран TV:           1280x720 (DRS 1024x576 .. 1152x648 .. 1280x720 + Luma AMD CAS)
Экран GamePad DRC:  854x480 (DisplayIndex.TV зеркало по умолчанию; DisplayIndex.GamePad в режиме карты)
Лок частоты кадров: QualitySettings.vSyncCount = 2, Application.targetFrameRate = 30 (жёсткие 30.00 FPS)
Физика:             30..40 Гц адаптивно (пол 30 Гц), Time.maximumDeltaTime = 0.035f
Качество рендера:   masterTextureLimit = 0 (лок), pixelLightCount = 0 (лок), antiAliasing = 0,
                    anisotropicFiltering = Disable, blendWeights = TwoBones, lodBias = 0.72f,
                    Shader.globalMaximumLOD = 400, Shadows = NONE, Water = LOW, AO = false, Bloom = false
Скиннинг:           PlayerSettings.gpuSkinning = False (CPU skinning -> 0 GX2 StreamOut stalls)
Аудио:              583/583 GCADPCM (FMOD_HARDWARE, 120 МГц AX DSP), 32 real / 128 virtual voices,
                    TV + GamePad одновременно (RPX патч 0x0465D2AC -> nop)
Память / RPX:       cos.xml max_codesize = 0x09400000 (148 МБ), real Wii U: SqAABBTree BVH + DRC ON
```

---

## 4. Эволюция производительности и финальные метрики (`v34` -> `v40`)

| Метрика | `v34` (реальная Wii U) | `v36` (реальная Wii U) | `v38` (реальная Wii U) | `v40` (текущий релиз, Cemu + Wii U Sim) |
|---|---|---|---|---|
| **MainMenu (720p)** | `19.5 FPS` (`45.8 мс`) | `30.0 FPS` (`12.5 мс`) | **`30.0 FPS`** | **`30.0 FPS` натив 720p** |
| **Ранчо (День 87–91)** | `25.6 FPS` (`35.2 мс`) | `29.6–29.9 FPS` | **`29.5–30.1 FPS` (`max 33–43 мс`)** | **`29.9–30.1 FPS`** (в т.ч. с открытой картой на GamePad!) |
| **Мшистый покров (Moss)** | `15.1 FPS` (`61.4 мс`) | `25.9 FPS` (`31.9 мс`) | **`28.0–29.9 FPS`** | **`28.5–30.0 FPS`** (+ фикс Охотников/Vault) |
| **Пики при беге (`max`)** | `69–90 мс` | `116–162 мс` (фризы `FindObjectsOfType`) | **`33–47 мс` (0 фризов)** | **`33–55 мс` (0 фризов)** |
| **GC аллокации в мире** | `+410..680 KB/s` | `+147 KB/s` | **`+123 KB/s`** | **`+123 KB/s`** |
| **Загрузка мира (`U2` анимации)** | `13.7 мс @ 60 Гц` | `13.7 мс @ 60 Гц` | **`1.0 мс @ 30 Гц`** | **`1.0 мс @ 30 Гц` + музыка меню** |
| **Ошибки шейдеров / FMOD / C#** | `0 / 0 / 0` | `0 / 0 / 0` | `0 / 0 / 0` | **`0 / 0 / 0`** |

---

## 5. Универсальный чеклист переноса на новый Unity-порт для Wii U

Порядок действий с максимальной отдачей на каждый день работы в следующем порте:

1. **День 1 — Фундамент и инструменты диагностики (до любых оптимизаций)**:
   - Сразу собрать нативный `*.rpl` с zero-stall кольцевым логгером на Core 0 + аппаратными таймерами `F / U1 / U2 / R / W` (`Rc/Rd/Rcas/Rw/U2l/U2c`) + `gcKBs` + опциональным `WIIU_DIAG=1`.
   - Сразу развести `Unity-master.rpx` (реальная Wii U с `SqAABBTree`) и `Unity-master-cemu.rpx` (Cemu с `BucketPruner`).
   - Сразу настроить крипто-упаковщик WUP с `otp.bin[0xE0:0xF0]`, правильным `max_codesize` и `FlushQuota` для `/$SAVE`.
2. **День 2 — Аппаратное аудио и освобождение Core 2**:
   - Перевести **100% AudioClip** в `GCADPCM` (`m_CompressionFormat = 8`, `m_LoadType = 0`, 24 кГц моно для коротких SFX, порог стриминга `128 КБ`) и применить патч RPX `0x0465D2AC -> nop` для звука на GamePad.
   - Поставить `Time.maximumDeltaTime = 0.035f`, `vSyncCount = 2` (30 FPS) и `PlayerSettings.gpuSkinning = False`.
3. **День 3 — Офлайн-оптимизация мира, текстур и шейдеров (главный буст GPU)**:
   - Статический батчинг мира + Step 7 Prune мёртвых объектов + `Float16`/Forsyth VBO + Dual-Volume PVS + нативный `layerCullDistances`.
   - Straight-alpha мипмапы (`_resize_rgba_straight`), без мипов на декали/проекторы.
   - Аудит всех шейдеров: удалить `GrabPass`, развернуть `while`-циклы, вернуть Early-Z/Hi-Z (`KILL_ENABLE=0`), убрать `gl_FrontFacing`, сократить TEX-выборки в ландшафтных/водных шейдерах.
   - Прикрепить Single-RT MEM1 `Luma-only AMD CAS` DRS (`720p -> 648p -> 576p`) только на игровую 3D-камеру (не на меню!).
4. **День 4 — Core 1 CPU, Zero-GC и Core 2 SIMD**:
   - Вынести массовый пространственный куллинг аниматоров/костей на Core 2 (Paired Singles + `dcbt` + 1 bulk P/Invoke).
   - Предрегистрировать все WorldSpace Canvas / ParticleSystem / PointLight один раз через `Resources.FindObjectsOfTypeAll` (`scene.buildIndex`) + event-хуки на спавн (0 `FindObjectsOfType` в рантайме!).
   - Прогнать `WIIU_DIAG=1` на **тяжёлом позднем сохранении**, убить топ-10 горячих методов (`Update`/`FixedUpdate`), убрать enum-боксинг/LINQ/`Collision.contacts` аллокации, добавить `+16 МБ` предрасширение Boehm Heap и паузный GC.
5. **День 5 — UI, быстрые загрузки и фичи Wii U (GamePad DRC)**:
   - Изолировать анимированные узлы HUD и `LoadingUI` в под-`Canvas`, заменить `Mask -> RectMask2D` (кроме `Filled` и stencil-шейдеров), заменить `StatusBar`-маски на `Image.Type.Filled`, поставить `ShouldProcessMouse()` и `WiiUInputFieldGate`.
   - Для 2-го экрана GamePad: держать `IsDRCBufferDisabled = 0`, рендерить UI второго экрана в **64×64-выровненный** RT (`1024×576`) по требованию (`3/15 Гц`), хранить `worldCamera.targetTexture = null` в покое для 1:1 сенсора и блокировать `MouseBindingSource` от утечки тача в 3D-геймплей.
   - Перед каждым релизом сверять Cemu-логи через откалиброванную модель `wiiu_perf_model.py` на тяжёлом сохранении и проверять 0 ошибок на скриншотах.
