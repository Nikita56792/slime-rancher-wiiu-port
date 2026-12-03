# Руководство по аппаратной оптимизации Unity-портов для Nintendo Wii U (на базе Slime Rancher v1.2.2 -> Wii U v35)

> **Назначение документа**: полная инженерная база знаний, собранная в ходе портирования и оптимизации **Slime Rancher v1.2.2** (`TitleID: 0005000021000002`, `WUP-P-SLIM`) под **реальную консоль Nintendo Wii U (stock GPU 550 МГц)**. Используйте этот документ при любых дальнейших правках проекта и как эталонную шпаргалку при портировании других Unity-игр на Wii U.

---

## 1. Аппаратная архитектура Wii U и целевые бюджеты

| Подсистема | Характеристики Wii U (stock) | Реальные ограничения и бюджет для 40+ FPS (≤25 мс/кадр) |
|---|---|---|
| **CPU (IBM Espresso)** | 3× PowerPC 750CL @ **1.24 ГГц** (in-order, 2-way superscalar), **Paired Singles SIMD** (2× `float32`/такт) | Нет OoO — кэш-промахи и ветвления крайне дороги. Использовать `dcbt` prefetch и Paired Singles (`-Wa,-m750cl`). |
| **Кэши CPU** | L1: 32 КБ I + 32 КБ D на ядро; **частные L2**: Core 0 = **512 КБ**, Core 1 = **2 МБ**, Core 2 = **512 КБ** | Core 1 (2 МБ L2) идеально подходит для главного потока Unity/PhysX; Core 2 (512 КБ L2) — для плотных потоковых циклов SIMD с маленьким рабочим набором (≤256 КБ). |
| **GPU (AMD Latte / TeraScale 2)** | **550 МГц** stock (320 ALU, 16 TMU, 8 ROP, 5-wide VLIW) | Узкие места: **TMU** (выборки текстур/трипланарка), **ROP/fillrate** (овердроу, `discard`, `GrabPass`), **Command Processor** (число draw calls). Цель: ≤280–320 draw calls/кадр, Early-Z/Hi-Z включён. |
| **MEM1 (eDRAM)** | **32 МБ** сверхбыстрой памяти (~50+ ГБ/с), привязанной к GPU | Сюда помещаются активные RenderTargets и Depth/Hi-Z. **Никогда** не допускать `GrabPass` (выталкивание eDRAM в MEM2). Отключение второго DRC-буфера (`IsDRCBufferDisabled`) высвобождает **+4.5 МБ MEM1**. |
| **MEM2 (DDR3 Unified)** | **1 ГБ** доступен игре (общая пропускная способность **12.8 ГБ/с** на CPU+GPU+DMA) | Реальный потолок: `Rsv + GC + max_codesize ≤ ~825 МБ` (на 1 ГБ ОС+Aroma). Для `Slime Rancher`: `max_codesize = 0x09400000` (148 МБ), целевой `Rsv ≤ 545 МБ`. Снижать трафик VBO (`Float16` + Forsyth) и текстур (DXT/BC + mipmaps). |
| **Audio DSP (AX)** | Выделенный **120 МГц DSP**, аппаратный декодер **GCADPCM** (16:4.5 сжатие) | При воспроизведении Vorbis/PCM через программный FMOD съедает CPU. При транскодировании в `GCADPCM` (`FMOD_HARDWARE`) нагрузка на CPU падает практически до **0%**. |

---

## 2. Карта потоков `Unity-master.rpx` и архитектурные границы движка

Анализ бинарника Unity 5.4.x Wii U (`Unity-master.rpx`) показал жёсткую привязку потоков:

- **Core 0 (L2 512 КБ, частично занят Cafe OS / драйвером)**:
  - Системные сервисы ОС, `AxTunnel` / аудио-интерфейс, поток рендера GX2 (`GfxDevice`).
  - По документации Cafe OS игре доступно ~30–50% Core 0 — нельзя вешать на него тяжёлые блокирующие вычисления, иначе затыкается подача команд в GPU.
- **Core 1 (L2 2 МБ, полностью отдан игре)**:
  - Unity Main Thread, Mono AOT (`Assembly-CSharp_dll.rpl`), PhysX 3.3, `Update`/`FixedUpdate`/`LateUpdate`, culling.
- **Core 2 (L2 512 КБ, полностью отдан игре)**:
  - По умолчанию почти простаивает (программное аудио + редкие фоновые задачи). После переноса аудио на AX DSP ядро Core 2 свободно и доступно до 100% под наш нативный C-воркер (`SlimeSpatialC2`, приоритет `20`, строго ниже системного `AxTunnel`).

### Что НЕ поддерживается в `Unity-master.rpx` (не тратить время в будущих портах)
- `graphicsJobs` / multithreaded command list recording — отсутствуют в Wii U player.
- `Graphics.DrawMeshInstanced` — не реализован.
- GX2 Display Lists для произвольных Unity-батчей — не экспонированы в C#.
- Многопоточный PhysX — симуляция однопоточна на Core 1.
- `gl_FrontFacing` в пиксельных шейдерах — ломает компиляцию/логику в r600/Latte shader pipeline.

### Критичное разделение RPX: Real Wii U vs Cemu 2.6
- **`aotbuild/native-plugins/Unity-master.rpx`** (идёт в `title/code/` и в финальный WUP на реальную консоль): сохраняет штатный PhysX 3.3 `SqAABBTree` (`O(log N)` BVH). На реальном PowerPC работает стабильно и в **10× быстрее** линейного pruner.
- **`aotbuild/native-plugins/Unity-master-cemu.rpx`** (собран через `tools/patch_slime_rpx.py --cemu-bucket-pruner`, идёт ТОЛЬКО в `Cemu/mlc01`): включает `BucketPruner`. В **Cemu 2.6** присутствует баг PPC-рекомпилятора при инкрементальном перестроении `SqAABBTree` (через ~3.5 с после загрузки мира `Physics.Raycast` и `CharacterController` начинают возвращать пустоту и игрок проваливается сквозь пол).
- Скрипт [`tools/build_slime_title.py`](../tools/build_slime_title.py) **автоматически и строго** разводит эти два файла: `Unity-master.rpx` -> `title/code/`, `Unity-master-cemu.rpx` -> Cemu `mlc01`.

---

## 3. Аппаратное аудио: 120 МГц AX Audio DSP (`GCADPCM`)

- **Файлы**: [`tools/gcadpcm_enc.c`](../tools/gcadpcm_enc.c), [`tools/convert_slime_audio.py`](../tools/convert_slime_audio.py), `sharedassets2.assets` (`AudioManager`).
- **Как работает**:
  1. Все **583/583 AudioClip** транскодированы собственным C-кодером `tools/gcadpcm_enc` в нативный Nintendo GameCube/Wii/Wii U формат **GCADPCM**, упакованный в контейнер **FSB5**:
     - `mode = 6` (`FMOD_SOUND_FORMAT_GCADPCM`),
     - `chunk = 7` (коэффициенты ADPCM),
     - 2-байтный stereo interleave для стерео-треков,
     - в метаданных Unity AudioClip выставляется `m_CompressionFormat = 8`, что направляет FMOD в ветку `FMOD_HARDWARE` на **120 МГц AX DSP**.
  2. **432 коротких 3D SFX** переведены в **24 кГц Mono** и сжаты в 3.5× (итого **6.31 МБ** резидентно в RAM), порог стриминга поднят с `16 КБ` до `128 КБ` — устраняет дисковые фризы и чтение с NAND/USB при срабатывании SFX.
  3. В `AudioManager` выставлен лимит **32 реальных / 128 виртуальных голосов** (`AudioManager` в `sharedassets2.assets`/`globalgamemanagers`, как в ритейл-Cuphead — стерео GCADPCM занимает по 2 аппаратных голоса AX при ~0% CPU), а для всех нестриминговых клипов `m_LoadType = 0` (`DecompressOnLoad` -> `FMOD_HARDWARE` sample, как в 3 890 клипах Cuphead).
  4. **Критичный патч вывода на GamePad (DRC) для `FMOD_HARDWARE`**: `AudioSourceOutput.SetMainAudioOutput(TV | GamePad)` в `Unity-master.rpx` управляет **только** программным микшером (`FMOD_SOFTWARE`), а аппаратные голоса AX (`FMOD::ChannelWiiU::updateMix` @ `0x0465cb70`) по умолчанию имеют `mControllerSpeaker = 0` (только ТВ, DRC обнуляется!). В [`tools/patch_slime_rpx.py`](../tools/patch_slime_rpx.py) добавлен 1-инструкционный патч **`0x0465D2AC: 41820008 -> 60000000` (`nop`)**, который направляет 100% аппаратных голосов AX DSP одновременно на ТВ и на Wii U GamePad.
- **Эффект**: полное снятие декодирования Vorbis с CPU Core 1/Core 2, экономия памяти и полное отсутствие аудио-заиканий.

---

## 4. Core 2 Paired Singles SIMD воркер и куллинг костей за камерой

- **Файлы**: [`tools/native-plugins/slime_wiiu.c`](../tools/native-plugins/slime_wiiu.c) -> `title/code/slime_wiiu.rpl` (28 экспортов), [`tools/slime-compat/SlimeWiiUHelper.cs`](../tools/slime-compat/SlimeWiiUHelper.cs).
- **Реализация**:
  1. Нативный RPL скомпилирован с `-Wa,-m750cl` и использует инструкции **Espresso Paired Singles SIMD** (`psq_l`, `ps_sub`, `ps_mul`, `ps_madd`, `ps_sum0`) и программный предвыбор в кэш **`dcbt`** (под L1 32 КБ / L2 512 КБ Core 2).
  2. На Core 2 запускается фоновый поток `SlimeSpatialC2` (приоритет `20`, ниже `AxTunnel`), который асинхронно вычисляет расстояния и видимость (frustum + distance + hysteresis) массивов акторов, костей и пропов, не блокируя Core 1.
  3. **Куллинг рендеринга костей и анимаций за камерой и на дистанции**:
     - Для слаймов/куриц/пропов за пределами камеры или далеко от игрока отключаются дорогие компоненты визуального скиннинга и физики костей (`Animator`, `RubberBoneEffect`).
     - **Критично**: `Transform` (`xyz`), `Rigidbody`, физика столкновений, AI, голод, спавн плортов и любые взаимодействия с объектами продолжают работать на 100% — отключается **только** расчёт костей/анимаций, которые игрок не видит.
  4. Нативный PVS-запрос и быстрые пространственные битовые маски также вынесены в `slime_wiiu.rpl`.

---

## 5. CPU Core 1: Zero-GC, физика и оптимизация C# горячих точек

- **Файлы**: [`tools/slime-compat/SlimeWiiUHelper.cs`](../tools/slime-compat/SlimeWiiUHelper.cs), [`tools/slime-compat/RewriteSlimeWiiU.cs`](../tools/slime-compat/RewriteSlimeWiiU.cs).
- **Ключевые оптимизации**:
  - **`IdHandler.__WiiUNoOpUpdate`**: убран пустой/избыточный покадровый `Update` у тысяч `IdHandler` на ранчо.
  - **Событийный `DeactivateBasedOnGadgetMode`**: переведён с покадрового опроса на переключение по событию смены режима.
  - **`ResourceCycle` distant shake gate**: блокирует покадровое покачивание созревших плодов на деревьях вдалеке — предотвращает пробуждение до **1 956 `FixedJoint` / `Rigidbody`** на большом ранчо.
  - **Тайм-слайсинг и дистанционный троттлинг**: `SpawnResource`, `FireColumn`, `RotateObject`, `KeepUpright`, `SlimeDragUpdater`, AI-проверки.
  - **Zero-GC горячие пути**: устранены скрытые аллокации массивов/списков/LINQ в `ApplySlimeFaceMats`, `SphereOverlapTrigger`, `FirestormActivator`.
  - **Предварительное расширение Boehm GC heap (+12 МБ slack)** сразу после загрузки мира (`[WiiUGC]`) — убирает микрофризы от ранних GC-проходов (`GC=20..27 МБ` стабильно без пиков).
  - **Адаптивный физический тик 30..40 Гц**: жёсткий нижний предел **30 Гц** (никогда не опускать ниже 30 Гц — иначе ломается гравитация и прыжки), при запасе кадра автоматически поднимается до **40 Гц**.
  - **Двухэтапная асинхронная загрузка мира** (`PrepareWorldLoad` -> выгрузка `MainMenu` -> `AsyncLoadHigh` с `vSync=0`) — быстрый старт и на ~30 МБ ниже пик RAM при смене сцены.

---

## 6. GPU Latte: шейдеры, TMU, Hi-Z, GrabPass и Luma-only AMD CAS

- **Файлы**: [`tools/extract_slime_shaders.py`](../tools/extract_slime_shaders.py), [`tools/compile_slime_wiiu_shaders.py`](../tools/compile_slime_wiiu_shaders.py), [`aotbuild/shader-port/amdcas/luma_cas.frag`](../shaders/amdcas/luma_cas.frag).
- **Компиляция**: **2 821/2 821 PS + 965/969 VS + Luma CAS (712 Б)**, **0 ошибок** верификации на `10 994` R600-инструкциях.

### 6.1. Оптимизация ALU и TMU (ShaderForge & Triplanar)
1. **Развёртка всех `while(true)` `uint`-div fBM циклов ShaderForge**: 47 PS + 19 VS содержали 4/6/8-октавные циклы с целочисленным делением — все переведены в развёрнутый 2-октавный float (`0` циклов осталось).
2. **`SR/Slime/Eyes*` и `SR/FX/OasisBubble Low`**:
   - Шум свечения глаз закрыт быстрой проверкой `_EnableGlow > 0.001`.
   - `OasisBubble Low` сокращён с `8` до `4` TEX-выборок.
3. **`SR/Paintlight/Triplanar Topper` (30/30 вариантов)** — главный потребитель TMU на скалах и ландшафте:
   - Полностью сохранён **честный 3-осевой плавный трипланарный бленд** (нулевая деградация швов).
   - Удалены 3 мёртвые выборки `_TopperDetailTex`.
   - Добавлены ранние ветвления по `_UseMeshUVs`, `_Topper`, `_TopperSpecular`.
   - Добавлено плавное дистанционное затухание выборок `_Depth`/`_TopperDepth` на **25–42 м** (итого **5–12 TEX** вместо 25–31) и для `SandSea` в Стеклянной пустыне на **55–65 м** (`16 -> 7 TEX`).

### 6.2. Восстановление аппаратного Early-Z / Hi-Z
На TeraScale 2 любая инструкция `discard;` в пиксельном шейдере выставляет флаг `KILL_ENABLE=1` и **выключает аппаратный Early-Z / Hi-Z** для всего материала:
- **`SR/Actor/Recolor x8`** (1 117 построек на Ранчо и в Пустыне): удалён мёртвый `_Assemble` `discard;` -> `KILL_ENABLE=0`, Hi-Z полностью восстановлен.
- **`Leaves Plane` (30/30)**: ранний `discard;` поднят в самое начало шейдера до расчёта освещения.
- **`Ocean Water Low`**: расчёт пены (`_Foam`) закрыт проверкой мировой нормали.
- **`ZWrite Off` шейдеры (`Vac Cone`, `Tornado Low`)**: `discard;` заменён на `alpha = 0.0`.

### 6.3. Устранение `GrabPass` (stall MEM1 eDRAM -> MEM2)
В `sharedassets2.assets` навсегда заменены материалы с `GrabPass`:
- `Vac Cone (Refract)` -> `SR/FX/Vac Cone`
- `Dialogue ScreenBlur` -> `UI/Unlit/Transparent`
Это убирает дорогой синхронный слив буфера цвета из 32 МБ eDRAM в MEM2 DDR3 посреди кадра.

### 6.4. Single-RT MEM1 `Luma-only 5-tap AMD CAS` + DRS
- В [`aotbuild/shader-port/amdcas/luma_cas.frag`](../shaders/amdcas/luma_cas.frag) реализован облегчённый 5-выборочный Luma-only AMD Contrast Adaptive Sharpening (`712 Б` нативного R600-микрокода) в одном RenderTarget в MEM1.
- Динамическое разрешение (DRS) работает по ступеням `1280×720` (натив) -> `1152×648 + CAS` -> `1024×576 + CAS` (жёсткий пол **576p**).

### 6.5. Исправление Projector-декалей (`SR/Slime/Splat`)
При батчинге статической геометрии террейна тангенты отбрасываются (`tangent = 0`), а при мипмаппинге текстуры-маски с `Clamp` крайние пиксели на мипах 5–8 окрашиваются. Это приводило к огромным цветным пятнам слизи на земле. Исправлено на обоих уровнях:
- **Вершинный шейдер (`# --- V0`)**: если `dot(T, T) < 1e-6`, синтезируется ортонормальный касательный вектор из нормали (исключает `inversesqrt(0)` -> `NaN`).
- **Пиксельный шейдер (`# --- 0a-splat`)**: ранний `discard;` при выходе UV за `[0.002, 0.998]` или `vs_TEXCOORD8.x` вне `(0, 1)`, а выборка `_Decal` делается строго из mip 0 (`textureLod(_Decal, uv, 0.0)`).

---

## 7. Офлайн-пайплайн ассетов, VBO, PVS v2 и мипмапы

- **Файлы**: [`tools/merge_static_meshes.py`](../tools/merge_static_meshes.py), [`tools/optimize_level3_world.py`](../tools/optimize_level3_world.py), [`tools/convert_slime_assets.py`](../tools/convert_slime_assets.py).

| Оптимизация | Детали реализации | Измеренный эффект |
|---|---|---|
| **Статический батчинг `level3`** | Объединение террейна, скал, Desert/Oasis (`-335`), `Recolorizer` (`-564`), `GrassLOD`, `RuinArchLOD`, `IgnoreSectrBounds`, per-upgrade `ActivateOnProgressRange`, per-time-window `EnableOnlyDuringTimeWindow` (986 МРов гигантских деревьев Moss) | **24 434 подмеша -> 2 686 батчей** (`−21 748` draw calls; Moss `−3 945`, Reef `−3 169`, Desert `−3 500`, Ranch `−2 312`), MainMenu: `342 -> 63` (`−81.6%`), Ranch: `510 -> 311–467` draws/f |
| **Батчинг префабов `LandPlot` + Garden** | Статические части загонов/огородов/силосов + грядок (`patchOcaoca04` 34->6) и отключение 147 `castShadows==3` Shadow MR в `sharedassets2.assets` | **−251 + −145** draw calls на префабы, **0** лишних Shadow-only MR |
| **Step 7 Prune мёртвых объектов** | Удаление осиротевших `GameObject`/`MeshFilter`/`MeshRenderer` после батчинга с полной проверкой PathID | **−70 436 мёртвых объектов** в `level3`, `0` висячих ссылок, ускорение загрузки и `FindObjectsOfType` |
| **`Float16` + Tom Forsyth VBO** | 4-байтно выровненные `Float16` атрибуты (normal/UV/color) + переупорядочивание индексов под 32-entry post-transform cache | Применено к `level3` и **779** нечитаемым статическим мешам (`sa2`: 287, `sa3`: 492) — экономия пропускной способности MEM2 |
| **CPU Skinning (`gpuSkinning = False`)** | `gpuSkinning = False` в `globalgamemanagers` (вместо GX2 StreamOut) | Полностью убирает GX2 StreamOut MEM2 stalls (`DS StorageBuf 3 -> 0`), снижает `BeginRP/f 22 -> 16` (`−27%`) и `Barriers/f 21 -> 15` (`−28.6%`) |
| **Dual-Volume PVS v2** | `StreamingAssets/wiiu_pvs.bin` (4 029.9 КБ, **2 455 / 2 455** батчей 100% покрыты): Vol 0 Основной мир (`80×14×81`, 10 219 ячеек) + Vol 1 Стеклянная пустыня `Y=[950..1170]` (`19×11×49`, 2 523 ячейки) | Отсекает **>32%** батчей до подачи в GPU во всех биомах |
| **Straight-Alpha Mipmaps** | `_resize_rgba_straight()` в `convert_slime_assets.py` масштабирует RGB и Alpha независимо; `splat`/`decal` исключены из мипмаппинга | Полностью убраны «неоновые» артефакты на деревянных перилах (`objWoodKit01`) и цветные полосы от декалей слизи |

---

## 8. Запрещённые антипаттерны и грабли (Чеклист на будущее)

> [!CAUTION]
> Нарушение любого пункта ниже уже приводило к жёстким багам на Wii U / Cemu. Проверяйте этот список перед каждым изменением и в каждом новом порте!

1. **НИКОГДА не использовать одноосевой трипланарный хак (`wiiu_dom_uv`)** — появляются жёсткие полосы/швы на стыках граней скал. Всегда сохранять плавный 3-осевой бленд и оптимизировать через удаление мёртвых выборок, ветвления и дистанционное затухание `_Depth`.
2. **НИКОГДА не оставлять `gl_FrontFacing`** в GLSL для Wii U r600 компилятора.
3. **НИКОГДА не упрощать/децимировать невыпуклые `MeshCollider` гор, скал, насыпей и навесов** — приводит к невидимым дырам и провалам.
4. **НИКОГДА не использовать `try/catch` и прямые межклассовые вызовы между вспомогательными классами в `SlimeWiiUHelper.cs`** — Mono AOT компилятор Unity 5.4 Wii U генерирует некорректные таблицы переходов/EH в таких конструкциях.
5. **НИКОГДА не сжимать `RGBA`-текстуры через стандартный `PIL.Image.resize(..., LANCZOS)`** — Pillow умножает RGB на Alpha и делит обратно; текстуры с картой гладкости/маской в Alpha (как `objWoodKit01` с `mean_A = 6.6/255`) взрываются в яркие зелёно-красные пиксели на mip 1/2. Всегда ресайзить RGB и A раздельно (`_resize_rgba_straight()`).
6. **НИКОГДА не генерировать мипмапы для Projector-масок (`splat`, `decal`)** и всегда добавлять в Projector PS жёсткий `[0.002, 0.998]` frustum `discard;` + `textureLod(..., 0.0)`.
7. **НИКОГДА не класть `Unity-master-cemu.rpx` (`BucketPruner`) в консольный WUP**, и наоборот — **не класть `Unity-master.rpx` (`SqAABBTree`) в Cemu `mlc01`** (в Cemu 2.6 сломается физика через 3.5 с, а на реальной Wii U `BucketPruner` в 10× медленнее).
8. **НИКОГДА не опускать физику мира ниже 30 Гц** и **DRS ниже `1024×576`**.
9. **НИКОГДА не использовать `nuspacker-master/encryptKeyWith` из шаблонов** — брать реальный Wii U Common Key строго из `otp.bin[0xE0:0xF0]` и никогда не печатать ключи в логи.
10. **НИКОГДА не рассчитывать на `AudioSourceOutput.SetMainAudioOutput(TV | GamePad)` при переходе на `GCADPCM` (`FMOD_HARDWARE`)** — аппаратные голоса AX игнорируют этот флаг и молчат на GamePad без патча `0x0465D2AC -> nop` в `FMOD::ChannelWiiU::updateMix` (или явного `AudioSourceOutput.Assign` на каждом `AudioSource`).
11. **НИКОГДА не оставлять активный DRS RenderTarget (`WiiUAMDCAS`) поверх полноэкранных UI с собственным RenderTexture и `ForceStencilClear`** (как `RanchHouseUI` с `BeatrixCamera` 960×540) и не вызывать необработанный `AutoSaveDirector.SaveGameAndFlush()` без `GC.Collect()` и `try/catch` (`SaveAllNow()`).
12. **НИКОГДА не кэшировать `Levels.isSpecial()` только по `SceneManager.activeSceneChanged`** — событие вызывается *после* `Awake()` новой сцены, из-за чего `TimeDirector.Pause/Unpause` при загрузке мира оставляет `Time.timeScale = 0`. Всегда использовать живой zero-GC `SceneManager.GetActiveScene().buildIndex != 3`.
13. **НИКОГДА не ограничивать `cullSlimesLimit` / `cullAnimalsLimit` на `CellDirector` с `cd.isRanch == true`** — иначе движок начнёт удалять домашних слаймов и кур на ранчо.
14. **НИКОГДА не использовать ограничение `"r"` в PPC inline assembly `psq_l` / `psq_st`** — GCC может выделить `r0` (интерпретируется как `0`, мгновенный DSI-краш). Всегда использовать `"b"` (базовый регистр `r1..r31`) и проверять через `powerpc-eabi-objdump`.
15. **НИКОГДА не оставлять UI stencil `Mask` на элементах списков** (57× `StatusMask` в `AchievementsUI`) — но и **НИКОГДА не заменять их на 57 вложенных `RectMask2D`** (в Unity 5.4 `ClipperRegistry` пересобирает все 57 клипперов в `U2`, давая `23 мс` на Cemu) и не ломать `Image.Type.Filled`! Для прогресс-баров использовать прямой `cImg.type = Image.Type.Filled` (без `Mask` и без `RectMask2D`), а фон модальных окон (`AchievementsUI`, `PediaUI`) фиксировать одноразовым `RenderTexture` снимком (`WiiUFrozenBgCanvas`), чтобы не было чёрного фона при паузе 3D-камеры.
16. **НИКОГДА не переустанавливать `m_LoadType = 1` для `GCADPCM` аудиоклипов** (для аппаратного AX DSP обязательно сохранять `m_LoadType = 0` и в ветке кэша `convert_slime_audio.py`, и в `convert_slime_assets.py`).
17. **НИКОГДА не удалять stencil `Mask` в `MapUI`** — все 4 шейдера `SR/UI/Map*` жестко проверяют `stencil ref=1, comp=LEqual`; конвертация `Viewport` `Mask -> RectMask2D` делает карту полностью пустой.
18. **НИКОГДА не оставлять `Time.maximumDeltaTime > 0.035f`** на 30 FPS Wii U — при просадке кадра выше 33 мс `maximumDeltaTime = 0.068f` запускает **2.0 физических тика за кадр** («спираль смерти» PhysX: `F = 12.8..23.4 мс` в Moss Blanket). Ограничение `0.035f` удерживает `≤ 1.0t/кадр` при сохранении `≥ 30 Гц` физики.
19. **НИКОГДА не включать `PlayerSettings.gpuSkinning = True` на Wii U** — GX2 StreamOut вызывает синхронные MEM2-флаши и дополнительные RenderPass/Barrier (`BeginRP +27%`, `Barriers +28.6%`).
20. **НИКОГДА не доверять «сырым» миллисекундам Cemu на Apple Silicon** и **не тестировать оптимизации на пустом сейве «День 7»** — всегда прогонять логи на тяжёлом сохранении «День 87» (`SIM_WIIU=1 HEAVY_SAVE=1 bash tools/test_slime_cemu.sh`) и через [`tools/wiiu_perf_model.py`](../tools/wiiu_perf_model.py), откалиброванный по реальным логам консоли (`mem=849MB`).
21. **НИКОГДА не вешать `WiiUAMDCAS` (DRS RenderTarget) на `MainMenu`** — в `MainMenu` при переключении `Tier 0 -> 1` через ~2.5 с экран становится чёрным; без CAS `MainMenu` и так работает нативно 720p 30 FPS (`12.5 мс` на реальной Wii U).
22. **НИКОГДА не вызывать `FindObjectsOfType<T>()` периодически во время геймплея на 1.24 ГГц Wii U** — при ~25 000 объектах в `worldGenerated` каждый вызов тормозит на **`116–162 мс`** (3 вызова подряд = серия из 3–4 резких пролагиваний каждые пару секунд при беге). Все мировые куллеры (`WorldSpace Canvas`, `ParticleSystem`, `Point Light`) должны предрегистрироваться **один раз** при загрузке сцены через `Resources.FindObjectsOfTypeAll<T>()` со строгим фильтром `go.scene.IsValid() && go.scene.buildIndex == 3` (чтобы захватить и активные, и гибернированные сектора и не трогать префабы), а динамически построенные участки/гаджеты дорегистрировать через event-хуки (`LandPlot.Awake`, `Gadget.Awake`).

---

## 9. Итоговое сравнение метрик (`v35` -> `v36` -> `v37`)

| Метрика | `v35` (реальная Wii U) | `v36` (реальная Wii U) | `v37` (текущий релиз, Cemu Wii U Sim) |
|---|---|---|---|
| **Кадр мира (медиана, мс)** | `41.1 мс` (**22.7 FPS**) | **`31.9 мс` (25.9 FPS; Ранчо 29.6–29.9 FPS, Пустыня 28.5 FPS)** | **`27.6–29.6 мс` (30.0 FPS Ранчо/Риф; 28.4–30.0 Moss)** |
| **Render (`R`, мс)** | `15.9 мс` (пики `41.5 мс`) | **`8.8 мс` (−45%, 0 пиков >15 мс!)** | **`~8.8–10.6 мс`** (262 Canvas, 1022 PS, 426 Light в куллере) |
| **Пики кадра при беге (`max`)** | `69 мс` | `116–162 мс` (3–4 фриза подряд из-за `FindObjectsOfType`) | **`47–55 мс` (0 фризов, ZERO runtime `FindObjectsOfType`)** |
| **GC аллокации (День 87–91)** | `+410..680 KB/s` | **`+147 KB/s` (−4×; фикс `HashSet<Entry>` boxing и др.)** | **`+123 KB/s`** (+ фикс `SlimeHover` и `ObjectPool.Spawn` лога) |
| **`MainMenu`** | чёрный экран через 2.5 с | **исправлено (натив 720p 30 FPS, `12.5 мс`)** | **натив 720p 30 FPS** |
| **Ошибки шейдеров / FMOD / C#** | `0` / `0` / `0` | `0` / `0` / `0` | **`0` / `0` / `0`** |

---

## 10. Быстрая шпаргалка пайплайна сборки и моделирования Wii U

- **Ассеты и текстуры** (системный `python3` с `numpy`/`UnityPy`/`etcpak`):
  - `python3 tools/convert_slime_assets.py`
  - `python3 tools/merge_static_meshes.py` / `python3 tools/optimize_level3_world.py`
- **Аудио (AX DSP)**:
  - `python3 tools/convert_slime_audio.py`
- **Шейдеры (Latte R600)** (`.venv/bin/python`):
  - `.venv/bin/python tools/extract_slime_shaders.py && .venv/bin/python tools/compile_slime_wiiu_shaders.py`
- **C# AOT + сборка тайтла и разведение RPX**:
  - `.venv/bin/python tools/build_slime_aot.py && .venv/bin/python tools/build_slime_title.py`
- **Тест в Cemu + калиброванный прогноз реальной Wii U**:
  - `bash tools/test_slime_cemu.sh` (автоматически вызывает `python3 tools/wiiu_perf_model.py`)
  - `python3 tools/wiiu_perf_model.py --budgets /Volumes/SD/slime_wiiu.log boot-logs/slime-v35-full.txt`
- **Упаковка, крипто-проверка и запись на SD-карту**:
  - `python3 tools/pack_slime_wiiu_console.py --reuse-meta-art --exclude-seed-save`
