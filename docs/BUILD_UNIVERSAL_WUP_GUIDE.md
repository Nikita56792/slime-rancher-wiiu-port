# Инструкция по сборке универсального установочного WUP-пакета Slime Rancher для Wii U

Этот документ описывает точный порядок сборки **универсального установочного WUP-пакета** (`Title ID: 0005000021000002`, `WUP-P-SLIM`), который устанавливается через **WUP Installer GX2** или **NUSspli** на **любую розничную Wii U любого региона (EUR / USA / JPN)** с **Aroma**, **Tiramisu**, **Mocha** или другим CFW (с включёнными `sigpatches`).

---

## 1. Требования к универсальности пакета

Чтобы пакет подходил для всех консолей, а не только для одной приставки, должны выполняться все 7 условий (они автоматически обеспечиваются скриптами ниже):

1. **Глобальный ключ шифрования (Wii U Common Key)** — берётся из `otp.bin[0xE0:0xF0]`. Этот ключ одинаков для всех розничных Wii U в мире. Никакие уникальные ключи конкретной консоли в пакет не попадают, сам `otp.bin` в пакет не включается и никогда не выводится в логи.
2. **Неперсонализированный тикет (`title.tik`)** — `console_id = 0x00000000`, `eshop_acct = 0x00000000`, `common_key_idx = 0`.
3. **Region-Free (`title/meta/meta.xml`)** — `<region type="hexBinary" length="4">FFFFFFFF</region>`, `drc_use = 1` (поддержка GamePad и отдельного экрана карты).
4. **Консольный `Unity-master.rpx`** — собран **без** `--cemu-bucket-pruner` (используется аппаратно-быстрый PhysX `SqAABBTree` BVH `O(log N)`) и **без** `--drc-disable` (`IsDRCBufferDisabled = 0`, чтобы работал рендер карты на экране Wii U GamePad), с патчем AX DSP аудио на TV + GamePad.
5. **Чистая сборка без тестовых сохранений** — обязательно передавать `--exclude-seed-save` в `pack_slime_wiiu_console.py`, чтобы в пакет не попала папка `StreamingAssets/seed_save`.
6. **Без логирования на SD-карту (для публичного релиза)** — нативный плагин `slime_wiiu.rpl` собирается с флагом `--no-log` (`-DWIIU_NO_LOG`), полностью удаляя `FS*`/`OSReport` и запись `/vol/external01/slime_wiiu.log` при сохранении всех 39 экспортов (DRS, динамическая физика, Core 2 Spatial Culler, `WiiU_RubberBoneStep4`).
7. **FAT32-совместимость и чистота дерева** — каждый `.app`-файл строго `< 4 ГБ` (в текущей сборке максимум `857.1 МБ`), отсутствуют служебные файлы macOS (`._*`, `.DS_Store`).

---

## 2. Необходимое окружение и исходные зависимости

Рабочий каталог репозитория:

```bash
cd "/path/to/slime-rancher-wiiu-port"
```

Необходимые инструменты:
- **Python venv**: `.venv/bin/python` (для AOT/ассет-пайплайна) и системный `python3` с `cryptography` (для `pack_slime_wiiu_console.py`).
- **Mono**: `mcs` + `Mono.Cecil.dll` (`/Library/Frameworks/Mono.framework/...`) — для компиляции `SlimeWiiUHelper.cs` и `RewriteSlimeWiiU.cs`.
- **Docker**: образ `subnautica-mono-debug` (запущенный Docker Desktop) — для Full-AOT компиляции C# DLL в PowerPC GHS ABI.
- **devkitPro (devkitPPC + wut + tools)**: `/opt/devkitpro/devkitPPC/bin`, `/opt/devkitpro/wut`, `/opt/devkitpro/tools/bin` (`elf2rpl`, `rplexportgen`, `readrpl`) — для сборки `slime_wiiu.rpl`.
- **Java + NUSPacker**: `NUSPacker.jar` (путь прописан в `tools/pack_slime_wiiu_console.py`).
- **Консольный `otp.bin`** (1024 байта, нужен только на этапе упаковки для извлечения общего Wii U Common Key `0xE0..0xF0`): ищется автоматически в `~/Downloads/openbr-wiiu-work/console-private/otp.bin` или `/Volumes/SD/otp.bin`, либо задаётся через `--otp /path/to/otp.bin`.
- **Внешние доноры (для полной сборки с нуля)**:
  - PC-версия Slime Rancher 1.2.2 (`~/Desktop/depot_433342/SlimeRancher_Data`)
  - Распакованный донор `Cuphead_v130_decrypted` (движок Unity 5.6.5p4 `Unity-master.rpx`, BCL/Unity DLL и RPL, шаблоны `meta.xml`/`app.xml`/`cos.xml`)
  - Инструменты `subnautica-wiiu-sprint` (`mono-cross89`, `tools/mono-pack/package.py`).

---

## 3. Быстрая сборка универсального релизного WUP-пакета (без логирования)

Используйте этот способ, когда ассеты (`title/content/Data/`) и `Unity-master.rpx` уже собраны, а вы изменили код C# (`tools/slime-compat/`) или нативный плагин (`tools/native-plugins/slime_wiiu.c`), либо хотите пересобрать чистый релиз.

### Шаг 1. Собрать нативный плагин `slime_wiiu_nolog.rpl` (без логирования на SD)

```bash
bash tools/native-plugins/build_slime_rpl.sh --no-log
```

Проверка, что в релизном `.rpl` нет `FS*`/`OSReport`, но сохранены все 39 экспортов:

```bash
/opt/devkitpro/tools/bin/readrpl -i aotbuild/native-plugins/slime_wiiu_nolog.rpl
```

В списке импортов `coreinit` должны быть только потоки/таймеры/барьеры (`OSGetSystemTime`, `OSCreateThread`, `OSInitEvent`, `OSWaitEvent`, `OSSignalEvent`, `OSMemoryBarrier`, `OSSleepTicks` и т.д.) — **никаких `FSOpenFile`, `FSWriteFile`, `FSMount`, `OSReport`**.

### Шаг 2. Пересобрать Full-AOT DLL/RPL и синхронизировать `title/` (если менялся C#)

```bash
.venv/bin/python tools/build_slime_aot.py
.venv/bin/python tools/build_slime_title.py --code-only
```

Убедитесь в логе:
- `Compiled 50719 out of 50719 methods (100%)` (или 100% от текущего числа методов `Assembly-CSharp.dll`).
- `[sync] Updated code/ + Managed in .../title (rpx=Unity-master.rpx)`.

### Шаг 3. Упаковать и криптопроверить универсальный WUP-пакет (без логирования)

Команда ниже временно подставляет `slime_wiiu_nolog.rpl` в `title/code/slime_wiiu.rpl`, собирает и независимо расшифровывает/проверяет WUP-пакет, сохраняет SHA-256 и автоматически возвращает отладочный `slime_wiiu.rpl` в `title/code/` (чтобы не ломать последующую отладку):

```bash
set -euo pipefail
ORIG_RPL="title/code/slime_wiiu.rpl"
BAK_RPL="/tmp/slime_wiiu_debug_bak.rpl"
cp "$ORIG_RPL" "$BAK_RPL"
restore() {
  cp "$BAK_RPL" "$ORIG_RPL"
  rm -f "$BAK_RPL"
}
trap restore EXIT

cp aotbuild/native-plugins/slime_wiiu_nolog.rpl "$ORIG_RPL"

python3 tools/pack_slime_wiiu_console.py \
  --reuse-meta-art \
  --exclude-seed-save \
  --stage-dir out/wiiu-console-stage-nolog \
  --nus-out out/SlimeRancher_WiiU_NoLog

# Записать контрольные суммы SHA-256 и удалить временный staging
(cd out/SlimeRancher_WiiU_NoLog && find . -type f ! -name '._*' | sort | xargs shasum -a 256) \
  > out/SlimeRancher_WiiU_NoLog_SHA256SUMS.txt
rm -rf out/wiiu-console-stage-nolog
```

Ожидаемый успешный вывод:

```text
[pack] CRYPTO-VERIFIED PASS! 58 payload files & 23 .app contents
       max chunk = 857.1 MB (<4 GB FAT32), total = 902.4 MB -> .../out/SlimeRancher_WiiU_NoLog
```

> **Примечание**: если нужно собрать **отладочную** версию **с логированием** (`slime_wiiu.log` на SD), пропустите подмену `slime_wiiu_nolog.rpl` и выполните:
> ```bash
> bash tools/native-plugins/build_slime_rpl.sh
> cp aotbuild/native-plugins/slime_wiiu.rpl title/code/slime_wiiu.rpl
> python3 tools/pack_slime_wiiu_console.py --reuse-meta-art --exclude-seed-save
> rm -rf out/wiiu-console-stage
> ```
> Готовый отладочный пакет будет лежать в `out/SlimeRancher_WiiU`.

---

## 4. Полная сборка проекта с нуля (включая RPX, шейдеры, аудио и ассеты)

Выполняйте эти шаги только при полной пересборке с нуля или после изменения конвертеров ассетов/шейдеров/аудио/RPX:

### 4.1. Сборка пропатченных `Unity-master.rpx` (для консоли и для Cemu)

```bash
# 1. Консольный RPX (stock PhysX SqAABBTree BVH + AX DSP на TV/DRC + включённый DRC-буфер для карты на GamePad!)
python3 tools/patch_slime_rpx.py \
  --out aotbuild/native-plugins/Unity-master.rpx

# 2. RPX для Cemu (с Cemu-фиксом BucketPruner, только для локального эмулятора!)
python3 tools/patch_slime_rpx.py \
  --cemu-bucket-pruner \
  --out aotbuild/native-plugins/Unity-master-cemu.rpx
```

> **Важно**: никогда **не** добавляйте `--drc-disable` (сломает независимый вывод карты на экран Wii U GamePad) и никогда **не** ставьте `--cemu-bucket-pruner` в консольный `Unity-master.rpx` (на реальной Wii U это резко замедлит PhysX!).

### 4.2. Конвертация аудио в аппаратный GCADPCM (Latte AX DSP)

```bash
.venv/bin/python tools/convert_slime_audio.py --codec gcadpcm
```

### 4.3. Извлечение/компиляция шейдеров, конвертация ассетов, батчинг мира и запекание PVS v2

```bash
# Извлечение DX11-шейдеров и компиляция в Wii U GX2 CAFE blobs (platform=17)
.venv/bin/python tools/extract_slime_shaders.py
.venv/bin/python tools/compile_slime_wiiu_shaders.py

# Полная конвертация Unity 2017.1.3f1 -> Wii U 5.6.5p4 (targetPlatform=36)
.venv/bin/python tools/convert_slime_assets.py

# Статический батчинг мешей (WiiUBatch_level3_*) и оптимизация level3 (примитивные коллайдеры + слои + wiiu_pvs.bin)
.venv/bin/python tools/merge_static_meshes.py
.venv/bin/python tools/optimize_level3_world.py
```

### 4.4. Сборка нативного плагина, Full-AOT RPL и полного дерева `title/`

```bash
# Нативный плагин (обычный и без логирования)
bash tools/native-plugins/build_slime_rpl.sh
bash tools/native-plugins/build_slime_rpl.sh --no-log

# Патчинг C# DLL + Full-AOT PPC компиляция всех 4 игровых DLL + рештамповка 8 BCL/Unity RPL
.venv/bin/python tools/build_slime_aot.py

# Полная сборка дерева title/ (code/ + content/Data/ + Managed/ + app.xml/cos.xml/meta/)
.venv/bin/python tools/build_slime_title.py --max-codesize-hex 09400000
```

### 4.5. Генерация мета-графики Wii U (иконка, bootTvTex, bootDrcTex, bootSound) и криптоупаковка

При первом запуске (если `out/slime-meta` ещё не создан) запускайте **без** `--reuse-meta-art`:

```bash
set -euo pipefail
cp title/code/slime_wiiu.rpl /tmp/slime_wiiu_debug_bak.rpl
trap 'cp /tmp/slime_wiiu_debug_bak.rpl title/code/slime_wiiu.rpl; rm -f /tmp/slime_wiiu_debug_bak.rpl' EXIT
cp aotbuild/native-plugins/slime_wiiu_nolog.rpl title/code/slime_wiiu.rpl

python3 tools/pack_slime_wiiu_console.py \
  --exclude-seed-save \
  --stage-dir out/wiiu-console-stage-nolog \
  --nus-out out/SlimeRancher_WiiU_NoLog

(cd out/SlimeRancher_WiiU_NoLog && find . -type f ! -name '._*' | sort | xargs shasum -a 256) \
  > out/SlimeRancher_WiiU_NoLog_SHA256SUMS.txt
rm -rf out/wiiu-console-stage-nolog
```

---

## 5. Проверка универсальности и целостности перед публикацией / установкой

Выполните быструю проверку готового пакета (не печатает никаких ключей):

```bash
python3 - <<'PY'
import struct, xml.etree.ElementTree as ET
tik = open('out/SlimeRancher_WiiU_NoLog/title.tik', 'rb').read()
tmd = open('out/SlimeRancher_WiiU_NoLog/title.tmd', 'rb').read()
console_id = struct.unpack_from('>I', tik, 0x1D8)[0]
eshop_acct = struct.unpack_from('>I', tik, 0x1E8)[0]
common_key_idx = tik[0x1F1]
tid_tik = struct.unpack_from('>Q', tik, 0x1DC)[0]
tid_tmd = struct.unpack_from('>Q', tmd, 0x18C)[0]
meta = ET.parse('title/meta/meta.xml').getroot()
region = meta.findtext('region')
drc_use = meta.findtext('drc_use')

assert console_id == 0, f"Personalized console_id: {console_id:#x}"
assert eshop_acct == 0, f"Personalized eshop_acct: {eshop_acct:#x}"
assert common_key_idx == 0, f"Wrong common_key_idx: {common_key_idx}"
assert tid_tik == tid_tmd == 0x0005000021000002
assert region == "FFFFFFFF", f"Not region-free: {region}"
assert drc_use == "1", f"GamePad DRC disabled: {drc_use}"
print(f"UNIVERSAL CHECK PASS: TitleID={tid_tmd:016X} region={region} console_id=0 drc_use={drc_use}")
PY
```

Ожидаемый результат:
```text
UNIVERSAL CHECK PASS: TitleID=0005000021000002 region=FFFFFFFF console_id=0 drc_use=1
```

---

## 6. Копирование на SD-карту (macOS) и установка на Wii U

Чтобы на FAT32 SD-карте не было мусора macOS (`._*`), который может вызывать ошибки WUP Installer GX2, используйте точную команду с `dot_clean` и побайтовой сверкой SHA-256:

```bash
set -euo pipefail
SRC="out/SlimeRancher_WiiU_NoLog"
DST="/Volumes/SD/Install/SlimeRancher_WiiU"

rm -rf "$DST"
mkdir -p "$DST"
cp -R "$SRC"/. "$DST"/
dot_clean -m "$DST" 2>/dev/null || true
find "$DST" -name '._*' -delete

# Обязательная побайтовая сверка SHA-256 всех 31 файла
diff -u <(cd "$SRC" && find . -type f ! -name '._*' | sort | xargs shasum -a 256) \
        <(cd "$DST" && find . -type f ! -name '._*' | sort | xargs shasum -a 256)
sync
echo "SD DEPLOY + SHA-256 PASS"
```

### Установка на любой Wii U
1. Убедитесь, что на Wii U запущен CFW с включёнными **sigpatches** (в **Aroma** — модуль `01_sigpatches.rpx` в `sd:/wiiu/environments/aroma/modules/setup/`, в **Tiramisu/Mocha** — встроенные sigpatches).
2. Скопируйте папку `SlimeRancher_WiiU_NoLog` на SD-карту в `sd:/install/SlimeRancher_WiiU/`.
3. Откройте **WUP Installer GX2** или **NUSspli**, выберите `SlimeRancher_WiiU` и установите на **NAND** или **USB** (нужно ~910 МБ свободного места).
4. Запускайте игру прямо с домашнего экрана Wii U.

---

## 7. Частые ошибки, которых следует избегать

| Ошибка | Последствие | Как делать правильно |
|---|---|---|
| Использовать дефолтный ключ `encryptKeyWith` из NUSPacker вместо реального Common Key | Ошибка `0xFFFBF446` / повреждённая установка на реальной Wii U | Всегда упаковывать через `tools/pack_slime_wiiu_console.py` с реальным `otp.bin` |
| Забыть флаг `--exclude-seed-save` | Личные тестовые сохранения попадут в релиз | Всегда передавать `--exclude-seed-save` |
| Не подменить `slime_wiiu.rpl` на `slime_wiiu_nolog.rpl` | На SD-карте пользователя будет создаваться `slime_wiiu.log` | Собирать `build_slime_rpl.sh --no-log` и упаковывать именно `slime_wiiu_nolog.rpl` |
| Оставить файлы `._*` на SD-карте с macOS | Сбои чтения в WUP Installer GX2 | Выполнять `dot_clean -m` и `find "$DST" -name '._*' -delete` + `sync` |
| Передать `--drc-disable` в `patch_slime_rpx.py` | Чёрный экран на GamePad при включённой карте на GamePad | Не передавать `--drc-disable` |
| Положить `Unity-master-cemu.rpx` в консольный пакет | Падение FPS из-за `O(N)` BucketPruner в PhysX на Espresso | В `title/code/Unity-master.rpx` всегда класть консольный RPX без `--cemu-bucket-pruner` |
| Не запускать криптопроверку пакета | Битый `.app`/`.h3` обнаружится только на консоли | `pack_slime_wiiu_console.py` автоматически выполняет полную AES-CBC + TMD + H0/H1/H2/H3 + FST проверку (`CRYPTO-VERIFIED PASS!`) |
