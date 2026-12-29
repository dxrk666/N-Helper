<p align="center">
  <img src="docs/screenshots/logo.png" alt="Логотип N-Helper" width="96" />
</p>

<h1 align="center">N-Helper</h1>

<p align="center">
  <b>Лёгкая open-source утилита управления для ноутбуков Acer Nitro и Predator.</b><br/>
  Один файл ~2.5 МБ · ~25 МБ ОЗУ в фоне · Без телеметрии · Лицензия MIT
</p>

<p align="center">
  <a href="https://github.com/dxrk666/N-Helper/releases/latest"><img src="https://img.shields.io/github/v/release/dxrk666/N-Helper?style=flat-square&color=ff6b00&label=Release" alt="Последний релиз" /></a>
  <a href="https://github.com/dxrk666/N-Helper/releases"><img src="https://img.shields.io/github/downloads/dxrk666/N-Helper/total?style=flat-square&label=Downloads&color=ff6b2b" alt="Всего загрузок" /></a>
  <a href="https://github.com/dxrk666/N-Helper/actions/workflows/build.yml"><img src="https://img.shields.io/github/actions/workflow/status/dxrk666/N-Helper/build.yml?style=flat-square&label=CI%20Build" alt="Статус сборки" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue?style=flat-square" alt="Лицензия MIT" /></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square" alt="Windows 10/11 x64" />
  <a href="https://github.com/sponsors/dxrk666"><img src="https://img.shields.io/badge/GitHub-Sponsors-ea4aaa?style=flat-square&logo=githubsponsors&logoColor=white" alt="GitHub Sponsors" /></a>
</p>

<p align="center">
  <a href="https://github.com/dxrk666/N-Helper/releases/latest"><b>Скачать релиз</b></a> ·
  <a href="#зачем-нужен-n-helper">Сравнение</a> ·
  <a href="#адаптивный-интерфейс-под-любой-ноутбук-acer">Адаптивный UI</a> ·
  <a href="#возможности">Возможности</a> ·
  <a href="#поддерживаемые-ноутбуки">Совместимость</a> ·
  <a href="#безопасность-приватность-и-античиты">Безопасность</a> ·
  <a href="https://github.com/dxrk666/N-Helper/discussions">Обсуждения</a>
  <br/>
  <a href="README.md">English</a> · <b>Русский</b>
</p>

---

<p align="center">
  <img src="docs/screenshots/amd-nitro-orange.png" alt="N-Helper AMD Nitro Orange Dark" width="880" />
</p>

## Зачем нужен N-Helper?

Штатные Acer NitroSense и PredatorSense используют тяжёлый стек Electron/UWP и несколько постоянных фоновых служб. **N-Helper** — чистая однопроцессная утилита на WinForms (MIT), вдохновлённая G-Helper, для прямого управления железом с минимальными накладными расходами.

| Параметр | NitroSense / PredatorSense | N-Helper |
|---|---|---|
| **Размер / стек** | ~300–500 МБ установщик + UWP/Electron | ~2.5 МБ один исполняемый файл (~1 МБ ZIP) |
| **ОЗУ в фоне** | 300–600+ МБ | ~25 МБ |
| **Фоновые службы** | Несколько постоянных служб Acer и телеметрии | Нет (один процесс в трее) |
| **Телеметрия** | Аналитика OEM и фоновые службы обновлений | Ноль сетевых запросов (проверка релизов только вручную) |
| **Управление железом** | Жёсткие пресеты под конкретную модель | Адаптивный WMI/EC, кривые кулеров, SMU/PL1-PL2, NVAPI, MUX, OSD |

---

## Адаптивный интерфейс под любой ноутбук Acer

N-Helper определяет реальные интерфейсы ноутбука (Acer WMI, EC HID, CPU AMD/Intel, GPU/MUX/Advanced Optimus, частоты экрана, 4-Zone RGB или одноцветную клавиатуру, CoolBoost, DTS) и автоматически скрывает неподдерживаемые блоки:

| Predator + Advanced Optimus + 240 Гц (`Predator Blue`) | Ноутбук без dGPU (`Light` + `Emerald`) |
| :---: | :---: |
| <img src="docs/screenshots/predator-blue.png" alt="Predator Blue Advanced Optimus" width="340" /> | <img src="docs/screenshots/light-igpu.png" alt="Светлая тема iGPU" width="340" /> |

| Intel + 4-Zone RGB + CoolBoost (`Nitro Red`) | Акценты бренда, темы и ручные обновления |
| :---: | :---: |
| <img src="docs/screenshots/intel-nitro-red-rgb.png" alt="Intel RGB Nitro Red" width="490" /> | <img src="docs/screenshots/extra-look.png" alt="Настройки вида и обновлений" width="351" /> |

<p align="center">
  <img src="docs/screenshots/telemetry-osd.png" alt="Полноэкранный оверлей телеметрии N-Helper без DLL-инъекций" width="638" /><br/>
  <sub>OSD 2.0 — Полноэкранный оверлей телеметрии без внедрения DLL (стили Card и Compact, частота dGPU в МГц с автоскрытием во сне D3, 10-сегментные полоски, 60-секундные графики мощности · Win32 <code>UpdateLayeredWindow</code>)</sub>
</p>

---

## Возможности

| Раздел | Функции |
|---|---|
| **Режимы питания** | NitroSense 3.x–5.0: `Эко` / `Тихий` / `Баланс` / `Произв.` / `Турбо` (по возможностям модели и AC/DC, включая автоматический канал `WindowsPowerPlan` на старых моделях CoolBoost без записи в WMI `0x0B`) + перехват клавиш **Nitro** / **Mode** в выделенном потоке (`WH_KEYBOARD_LL` + резерв `RawInput` `E0 75`) с переключением окна (show/hide) |
| **Вентиляторы** | `Авто` / `Макс` / 60 FPS **кривые CPU и GPU** по профилям, плавность спада (Fan Ramp), **CoolBoost**, усиленный **Анти-троттлинг** (гистерезис отпускания 9 °C, удержание/кулдаун 50 с), **Custom Fan Failsafe** (потеря датчика CPU → `Авто`) и неотключаемый **термопорог 95 °C / 98 °C** (`>= 85%` при `95 °C`, `100%` при `98 °C`) |
| **AMD Ryzen** | Живые `Vcore`, `STAPM / Slow / Fast`, `Radeon iGPU % / VRAM` и лимиты **Ryzen SMU** (5 пресетов) с автоматическим **восстановлением стокового baseline PM-таблицы** (`STAPM / Slow / Fast / TempLimitC`) при выходе из профилей с кастомными лимитами через [PawnIO](https://pawnio.eu/) для **Ryzen 4000/5000** (Renoir / Lucienne / Cezanne, mailbox `0x03B10564`, All-Core Curve Optimizer `0x55` на Cezanne) и **Rembrandt / Phoenix / Hawk Point+** (`0x03B10578`, CO `0x4C`) |
| **Intel Core** | Понижающие лимиты **PL1 / PL2** (`MSR 0x610`, не выше потолка `MCHBAR 0x59A0`), Windows EPP и CPU Boost через PawnIO |
| **NVIDIA GPU и MUX** | Строгий сон **D3**, BIOS MUX (`Гибрид / Дискрет.`), **Advanced Optimus (DDS)**, WhisperMode, разгон, а также независимые **Thermal Target** и **Clock Cap** на стоковых офсетах `0/0` (без активации GPU OC и пробуждения GPU из D3) |
| **Экран** | Частота обновления, адаптивное автопереключение **Сеть / Батарея** и **LCD Overdrive** |
| **Клавиатура и звук** | Авто **4-Zone RGB** (LightingHID `0xFF5A` / WMI-эффекты **NitroSense 3.1+**, цвет, быстрые шаги яркости с сохранением цветов по зонам; учёт **Windows 11 Dynamic Lighting**) или **одноцветная** яркость + автовыключение 30с + синхронизация подсветки по `Fn` без опроса; **DTS:X / TrueHarmony** |
| **Батарея и система** | **Лимит заряда 80%**, калибровка (с защитой схемы питания), здоровье (`mWh` и циклы), USB-зарядка, Keep Awake, Mic Pin, службы Acer, BIOS WMI, Boot Logo, бэкап JSON, обезличенный ZIP диагностики |
| **Игры и безопасность** | **Автопрофили приложений**, **Сцены** (AC/DC), **аппаратно-первичный двусторонний WinLock** (`Get/SetGamingProfile(0)` с программным резервом), **Telemetry OSD 2.0** без DLL-инъекций (`Compact` и `Card` с частотой dGPU в `MHz`, автоскрытие в D3), push-режим **Авто-Античит** и **CrashGuard** |
| **Оформление** | Тёмная / Светлая / Системная темы, **4 акцента** (`Nitro Orange`, `Nitro Red`, `Predator Blue`, `Emerald`), опциональный **Popup Fade In** (выкл. по умолчанию), **RU / EN**, ручная проверка обновлений |

---

## Поддерживаемые ноутбуки

N-Helper работает универсально на поколениях **NitroSense 3.x–5.0** и **PredatorSense** без жёсткой привязки к конкретной модели (проверено офлайн-эмуляцией матрицы из 80 OEM-моделей / 14 аппаратных архетипов, включая старые ноутбуки с CoolBoost вроде `AN515-45`):

- **Acer Nitro 5** (`AN515-*`, `AN517-*`)
- **Acer Nitro 16 / 17** (`AN16-*`, `AN17-*`)
- **Acer Nitro V 15 / V 16** (`ANV15-*`, `ANV16-*`)
- **Acer Predator Helios / Neo / Triton** (`PH315-*`, `PH16-*`, `PHN16-*`, `PT*`)
- **Процессоры:** AMD Ryzen Mobile (4000–8000 / Ryzen AI — `Renoir / Lucienne / Cezanne`, `Rembrandt / Phoenix / Hawk Point+`) и Intel Core Mobile (10–14 Gen / Core Ultra)

### Проверенные модели

- **Acer Nitro V 16** (`ANV16-41` — AMD Ryzen 7 8845HS, RTX 4050) — основная тестовая машина, полная поддержка
- **Acer Nitro V 15** (`ANV15-51` — Intel Core i5-13420H, RTX 3050)
- **Acer Nitro 5** (`AN515-45` — AMD Ryzen 5000, старый NitroSense 3.1 / CoolBoost) — проверено воспроизведением диагностики пользователя

> Если на вашей модели какая-то функция работает иначе — создайте [Model Support Issue](https://github.com/dxrk666/N-Helper/issues/new?template=model_support.yml) и приложите `NHelper-Diagnostics-*.zip` из **Дополнительно → Система → Диагностика** (серийные номера, имена пользователей и UUID автоматически вырезаются).

---

## Установка

1. **Скачайте последний релиз:** загрузите `NHelper-vX.Y.Z-win-x64.zip` (~1 МБ ZIP / ~2.5 МБ один исполняемый файл) со страницы [GitHub Releases](https://github.com/dxrk666/N-Helper/releases/latest) и распакуйте `NHelper.exe` в постоянную папку (например, `C:\NHelper\NHelper.exe`). Архив содержит `NHelper.exe`, `LICENSE` (MIT) и `COPYING` (LGPL-2.1 для модулей PawnIO).
2. **Установите .NET 10 Desktop Runtime (x64):** нужен один раз — [скачать с официального сайта Microsoft](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) (*«.NET Desktop Runtime 10.x — Windows x64»*).
3. *(Опционально)* **Установите драйвер PawnIO:** нужен только для телеметрии Ватт/Vcore процессора, лимитов AMD SMU или Intel PL1/PL2 — [скачать с pawnio.eu](https://pawnio.eu/). Без PawnIO утилита всё равно полностью работает через Acer EC/WMI.
4. **Запустите `NHelper.exe`:** разрешите запуск от администратора (нужно для Acer WMI/EC и задачи автозапуска), включите **Автозапуск** и при желании нажмите **Дополнительно → Система → Остановить и отключить**, чтобы службы Acer не перехватывали управление.

---

## Безопасность, приватность и античиты

- **Ноль фонового трафика:** утилита не отправляет аналитику и не скачивает файлы сама. Проверка обновлений запускается только по клику пользователя и открывает страницу GitHub Releases в браузере.
- **Безопасно для античитов:**
  - Полноэкранный оверлей работает через Win32 `UpdateLayeredWindow` **без внедрения DLL**.
  - **Авто-Античит** отслеживает процессы Vanguard / FACEIT / EAC / BattlEye, закрывает дескрипторы и выгружает `PawnIO.sys` до закрытия игры.
- **Безопасные настройки по умолчанию:** разгон GPU, лимиты CPU, ограничения батареи, прямой опрос EC, опасные параметры BIOS и запись Boot Logo выключены до явного подтверждения пользователя; Thermal Target и Clock Cap работают независимо на стоковых офсетах `0/0` без активации GPU OC, лимиты Intel только понижающие, **Custom Fan Failsafe** сбрасывает кулеры в `Авто` при потере датчика CPU с неотключаемым **термопорогом 95 °C / 98 °C** (`>= 85%` при `95 °C`, `100%` при `98 °C`), а **CrashGuard** откатывает тюнинг после неожиданного сбоя.
- **Неподписанный open-source бинарник:** релизные сборки компилируются открыто в GitHub Actions без платного сертификата подписи кода, поэтому SmartScreen или эвристика отдельных антивирусов могут выдавать ложное срабатывание. Проверить загрузку можно через **GitHub Build Provenance attestation** (`gh attestation verify NHelper-vX.Y.Z-win-x64.zip --repo dxrk666/N-Helper`) и `SHA256SUMS.txt` на странице релиза или собрав проект из исходников самостоятельно.

---

## Сборка из исходников

Требуется [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) для Windows:

```powershell
git clone https://github.com/dxrk666/N-Helper.git
cd N-Helper

# Прогон всех юнит-тестов (999 тестов)
dotnet test tests/NHelper.Tests/NHelper.Tests.csproj -c Release

# Сборка лёгкого single-file exe (~2.5 МБ)
dotnet publish app/NHelper.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o dist
```

### Офлайн-эмуляция железа и воспроизведение диагностики

```powershell
# Запуск UI на встроенном виртуальном архетипе модели (например, anv16-41, an515-45, ph16-71)
NHelper.exe --simulate anv16-41

# Запуск UI по локальному OEM .ini профилю NitroSense 3/4/5
NHelper.exe --simulate-ini path\to\model.ini

# Офлайн-воспроизведение архива диагностики пользователя NHelper-Diagnostics-*.zip
NHelper.exe --replay path\to\NHelper-Diagnostics-*.zip

# Запуск headless smoke-прогона матрицы моделей
NHelper.exe --simulate-smoke [--ini-dir <dir>] [--replay-zip <zip>]
```

Все режимы эмуляции и воспроизведения работают строго изолированно в памяти от реальных транспортов WMI/EC/PawnIO, сохранённых настроек и запущенного экземпляра в трее.

---

## Отказ от ответственности

> [!WARNING]
> - **Без связи с Acer Inc.:** N-Helper — независимый open-source проект, не связанный с Acer и не поддерживаемый производителем.
> - **Прямой доступ к оборудованию:** утилита напрямую взаимодействует с Acer WMI/EC, AMD SMU, лимитами питания Intel, NVIDIA NVAPI/NVML, PawnIO, настройками BIOS и EFI boot logo.
> - **Риски стабильности и BitLocker:** некорректные изменения лимитов питания, охлаждения, вентиляторов или параметров BIOS могут вызвать сбои оборудования или запрос ключа восстановления BitLocker.
> - **Без гарантий:** ПО предоставляется «как есть» (as is), без каких-либо гарантий — используйте на свой страх и риск.

---

## Поддержка проекта

Есть вопрос, идея для новой функции или отчёт о совместимости вашей модели? Загляните в [GitHub Discussions](https://github.com/dxrk666/N-Helper/discussions).

N-Helper остаётся бесплатным и open-source под лицензией MIT. Если хотите поддержать развитие проекта — в том числе покупку Windows code-signing сертификата, чтобы убрать предупреждение SmartScreen — это можно сделать через [GitHub Sponsors](https://github.com/sponsors/dxrk666).

---

## Лицензия и благодарности

- **Лицензия:** [MIT License](LICENSE) — свободное и открытое ПО.
- **Вдохновлено:** минималистичным интерфейсом в трее [G-Helper](https://github.com/seerge/g-helper) (чистая реализация под MIT; код и ресурсы под GPL не используются).
- **Модули аппаратной телеметрии:** неизменённые модули PawnIO под LGPL-2.1 из [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) (`COPYING` включён в релизный ZIP-архив и в [`assets/pawnio/COPYING`](assets/pawnio/COPYING)):

| Модуль | SHA-256 |
|---|---|
| `AMDFamily17.bin` | `DAE74615761B78BDF064DFB3E136252DDCC6FC727D88F14738D0E5800D427A91` |
| `IntelMCHBAR.bin` | `3F82B832D99B4AAC37D2A20FDB7C9BAA2A3BC0488612C9019C9484EB0E8A6EAE` |
| `IntelMSR.bin` | `30A5A302283DE1E080DFEE99E686ECA91D7E53E911095CB91A320FB961F1CE12` |
| `RyzenSMU.bin` | `301D9CA397108E09F31BFBD5AC4C9BB4F352A5DE68532C32DB3BA7DDCDE93450` |
