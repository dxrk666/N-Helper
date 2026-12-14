<p align="center">
  <img src="docs/screenshots/logo.png" alt="Логотип N-Helper" width="96" />
</p>

<h1 align="center">N-Helper</h1>

<p align="center">
  <b>Лёгкая open-source утилита управления для ноутбуков Acer Nitro и Predator.</b><br/>
  Один файл ~2.2 МБ · ~25 МБ ОЗУ в фоне · Без телеметрии · Лицензия MIT
</p>

<p align="center">
  <a href="https://github.com/dxrk666/N-Helper/releases/latest"><img src="https://img.shields.io/github/v/release/dxrk666/N-Helper?color=FF6B00&label=Release" alt="Последний релиз" /></a>
  <a href="https://github.com/dxrk666/N-Helper/actions/workflows/build.yml"><img src="https://img.shields.io/github/actions/workflow/status/dxrk666/N-Helper/build.yml?label=CI%20Build" alt="Статус сборки" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="Лицензия MIT" /></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6" alt="Windows 10/11 x64" />
</p>

<p align="center">
  <a href="README.md">English</a> · <b>Русский</b>
</p>

---

<p align="center">
  <img src="docs/screenshots/amd-nitro-orange.png" alt="N-Helper AMD Nitro Orange Dark" width="880" />
</p>

## Зачем нужен N-Helper?

Штатный Acer NitroSense / PredatorSense устанавливает тяжёлые службы и интерфейс, занимая 300–600+ МБ оперативной памяти и нагружая процессор в фоне. **N-Helper** — чистая однопроцессная утилита на WinForms с открытым исходным кодом (MIT), вдохновлённая компактностью G-Helper: мгновенное управление режимами питания, кривыми вентиляторов, лимитами CPU (AMD SMU и Intel PL1/PL2), видеокартой NVIDIA, частотой экрана, подсветкой клавиатуры, батареей и оверлеем всего за **~25 МБ ОЗУ**.

---

## Адаптивный интерфейс под любой ноутбук Acer

N-Helper автоматически определяет реальные возможности вашего ноутбука (Acer WMI, EC HID, CPU AMD/Intel, GPU/MUX/Advanced Optimus, частоты экрана, 4-Zone RGB или одноцветную клавиатуру, CoolBoost, DTS) и скрывает всё лишнее без пустых блоков:

| Intel + 4-Zone RGB + CoolBoost (`Nitro Red`) | Predator + Advanced Optimus + 240 Гц (`Predator Blue`) |
| :---: | :---: |
| <img src="docs/screenshots/intel-nitro-red-rgb.png" alt="Intel RGB Nitro Red" width="460" /> | <img src="docs/screenshots/predator-blue.png" alt="Predator Blue Advanced Optimus" width="320" /> |

| Ноутбук без dGPU (`Light` + `Emerald`) | Акценты бренда, темы и ручные обновления |
| :---: | :---: |
| <img src="docs/screenshots/light-igpu.png" alt="Светлая тема iGPU" width="320" /> | <img src="docs/screenshots/extra-look.png" alt="Настройки вида и обновлений" width="420" /> |

---

## Возможности

| Раздел | Функции |
|---|---|
| **Режимы питания** | `Эко` / `Тихий` / `Баланс` / `Произв.` / `Турбо` (отображаются только реально поддерживаемые моделью и источником питания AC/DC) + перехват физических клавиш **Nitro** и **Mode** |
| **Вентиляторы** | `Авто` / `Макс` / интерактивные 60 FPS **кривые кулеров CPU и GPU** для каждого профиля, плавность спада (Fan Ramp), **CoolBoost** (где поддерживается) и **Анти-троттлинг** |
| **AMD Ryzen** | Живые `Vcore`, `PM STAPM / Slow / Fast`, `Radeon iGPU % / VRAM` и гибкие лимиты **Ryzen SMU** (5 пресетов: `Cool / Quiet / Balanced / Perf / Max`) через подписанный драйвер [PawnIO](https://pawnio.eu/) |
| **Intel Core** | Безопасные понижающие лимиты **PL1 / PL2** (`MSR 0x610`, строго не выше потолка прошивки `MCHBAR 0x59A0`) + Windows EPP и CPU Boost через PawnIO |
| **NVIDIA GPU и MUX** | Строгое уважение сна **D3** (не будит видеокарту от батареи), BIOS MUX (`Гибрид / Дискрет.`), автоопределение **Advanced Optimus (DDS)**, WhisperMode, разгон Core/Mem, лимит температуры и частоты |
| **Экран** | Динамическая частота (`60–240 Гц`), режим **Авто (сеть/батарея)** и **LCD Overdrive** |
| **Клавиатура и звук** | Автоопределение **4-Zone RGB** (ENEK HID / WMI эффекты + выбор цвета + яркость) или **одноцветной** подсветки (ступенчатая яркость модели + автовыключение 30с), пресеты **DTS:X / TrueHarmony** |
| **Батарея и система** | **Лимит заряда 80%**, калибровка, здоровье батареи (`mWh` и циклы), USB-зарядка при выключенном ноуте, Keep Awake, фиксация микрофона (Mic Pin), остановка/восстановление служб Acer, просмотр BIOS (WMI), Boot Logo, бэкап JSON и диагностика ZIP |
| **Игры и безопасность** | **Автопрофили приложений** (выбор `.exe` или из запущенных окон), **Сцены в 1 клик** (с автопереключением AC/DC), полноэкранный **оверлей телеметрии** без внедрения DLL, **Авто-Античит** (автопауза и выгрузка PawnIO для Vanguard/FACEIT/EAC/BattlEye) и **CrashGuard** |
| **Оформление** | Тёмная / Светлая / Системная темы, **4 акцента бренда** (`Nitro Orange`, `Nitro Red`, `Predator Blue`, `Emerald`) для UI и логотипа `N`, автоопределение языка (**RU / EN**) и строго **ручная** проверка обновлений |

---

## Поддерживаемые ноутбуки

- **Acer Nitro 5** (`AN515-*`, `AN517-*`)
- **Acer Nitro 16 / 17** (`AN16-*`, `AN17-*`)
- **Acer Nitro V 15 / V 16** (`ANV15-*`, `ANV16-*`)
- **Acer Predator Helios / Neo / Triton** (`PH315-*`, `PH16-*`, `PHN16-*`, `PT*`)
- **Процессоры:** AMD Ryzen Mobile (4000–8000 / Ryzen AI) и Intel Core Mobile (10–14 Gen / Core Ultra)

> Если на вашей модели какая-то функция работает иначе — создайте [Model Support Issue](https://github.com/dxrk666/N-Helper/issues/new?template=model_support.yml) и приложите `NHelper-Diagnostics-*.zip` из **Дополнительно → Система → Диагностика** (серийные номера и UUID автоматически вырезаются).

---

## Установка

1. **Скачайте последний релиз:** `NHelper-v1.1.0-win-x64.zip` (~2.2 МБ) со страницы [GitHub Releases](https://github.com/dxrk666/N-Helper/releases/latest) и распакуйте `NHelper.exe` в постоянную папку (например, `C:\NHelper\NHelper.exe`).
2. **Установите .NET 10 Desktop Runtime (x64):** нужен один раз — [скачать с официального сайта Microsoft](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) (*«.NET Desktop Runtime 10.x — Windows x64»*).
3. *(Опционально)* **Установите драйвер PawnIO:** нужен только для телеметрии Ватт/Vcore процессора, лимитов AMD SMU или Intel PL1/PL2 — [скачать с pawnio.eu](https://pawnio.eu/). Без PawnIO утилита всё равно полностью работает через Acer EC/WMI.
4. **Запустите `NHelper.exe`:** разрешите запуск от администратора (нужно для Acer WMI/EC и задачи автозапуска), включите **Автозапуск** и при желании нажмите **Дополнительно → Система → Остановить и отключить**, чтобы службы Acer не перехватывали управление.

---

## Безопасность, приватность и античиты

- **Ноль фонового трафика:** утилита ничего не отправляет в сеть и ничего не скачивает сама. Проверка обновлений выполняется **только по вашему клику** (кнопка в «Вид и Бэкап» или клик по версии) и просто открывает страницу GitHub Releases в браузере.
- **Безопасно для античитов:**
  - Полноэкранный оверлей работает через Win32 `UpdateLayeredWindow` без внедрения DLL в игры.
  - **Авто-Античит** автоматически закрывает все дескрипторы и выгружает `PawnIO.sys` при запуске Vanguard / FACEIT / EAC / BattlEye.
- **Безопасные настройки по умолчанию:** разгон GPU, лимиты CPU и ограничения батареи по умолчанию выключены до явного включения пользователем.

---

## Сборка из исходников

Требуется [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) для Windows:

```powershell
git clone https://github.com/dxrk666/N-Helper.git
cd N-Helper

# Прогон всех юнит-тестов (333 теста)
dotnet test tests/NHelper.Tests/NHelper.Tests.csproj -c Release

# Сборка лёгкого single-file exe (~2.2 МБ)
dotnet publish app/NHelper.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o dist
```

---

## Отказ от ответственности

- N-Helper — независимый open-source проект, не связанный с Acer Inc. и не поддерживаемый производителем.
- Утилита напрямую взаимодействует с низкоуровневыми интерфейсами оборудования (Acer WMI/EC, AMD SMU, лимиты питания Intel, NVIDIA NVAPI/NVML, PawnIO, настройки BIOS и EFI boot logo).
- Некорректные изменения лимитов питания, охлаждения, вентиляторов или параметров BIOS могут привести к нестабильной работе, сбоям оборудования или запросу ключа восстановления BitLocker.
- ПО предоставляется «как есть» (as is), без каких-либо гарантий — используйте на свой страх и риск.

---

## Лицензия

Распространяется под лицензией [MIT](LICENSE). Модули PawnIO поставляются в неизменном виде под LGPL-2.1 (`assets/pawnio/COPYING`).
