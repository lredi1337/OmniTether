# Сборка и устройство

## Сборка

```powershell
# Камера и кодек: сначала, если папки native\bin нет. Нужны Visual Studio Build Tools с C++
powershell -ExecutionPolicy Bypass -File native\build.ps1

# ПК (.NET 10 SDK)
dotnet build pc\OmniTether.sln -c Debug
dotnet run --project pc\OmniTether.Tests          # самопроверка протокола (-- -v — с журналом, -- --no-audio — без звуковых устройств)
dotnet publish pc\OmniTether\OmniTether.csproj -c Release -p:SelfContained=true -p:EnableCompressionInSingleFile=true -o out

# Android (JDK из Android Studio; путь к Android SDK — в android\local.properties или ANDROID_HOME)
$env:JAVA_HOME = "C:\Program Files\Android\Android Studio\jbr"
cd android; .\gradlew.bat testDebugUnitTest assembleRelease
```

Ключ подписи релиза хранится вне репозитория: `%USERPROFILE%\.omnitether-signing\keystore.properties`
(storeFile, storePassword, keyAlias, keyPassword) или путь в `OMNITETHER_SIGNING`. Без него
получится неподписанный `app-release-unsigned.apk`, который не установится. Чтобы попробовать приложение без ключа, соберите `assembleDebug`.

Этот файл и ключ нельзя терять: без них обновление не установится поверх уже выпущенной версии. В репозиторий их добавлять нельзя.

## Устройство

```
protocol/                 протокол: PROTOCOL.md — общее подключение, SOUND/CAM/INPUT.md — что идёт внутри каналов
pc/OmniTether/            WPF, .NET 10
  UI/OmniWindow.*         общее окно: главная, функции, настройки, журнал, трей, QR, брандмауэр
  Core/Link/              общий порт: сопряжение, шифрование, каналы
  Core/                   IModule, настройки OmniTether, автозапуск, правило брандмауэра
  Modules/Sound|Cam|Input прежние программы в виде модулей (их окна стали вкладками)
pc/OmniTether.Tests/      самопроверка: второй конец протокола и все сценарии подключения
native/                   виртуальная камера и кодек (из CamTether)
android/                  Kotlin + Compose, пакет com.omnitether.app
  com/omnitether/app      главный экран, выбор ПК, настройки, связь функций
  com/omnitether/app/link общее подключение и каналы
  com/soundtether|camtether|mousetether   звук, камера, тачпад и клавиатура
```

Всё идёт через один порт — **59140** (TCP и UDP) — и всё зашифровано, включая звук. Телефон держит одно управляющее
соединение, а каждая функция открывает свой канал, поэтому видео не задерживает мышь и звук.

Старые приложения SoundTether, CamTether и MouseTether на телефоне по умолчанию не подключатся. Если они нужны, включите на
компьютере Настройки → «Поддержка старых приложений»: откроются прежние порты 59110/59111, 59120/59121 и 59130/59131.
Звук SoundTether при этом **не шифруется**.

Когда приложение уходит с экрана и звук не идёт, телефон самое большее через 15 секунд закрывает соединение, а при возвращении
восстанавливает его вместе с включёнными функциями. Пока играет динамик или работает микрофон, связь держится и в фоне.

Динамик и микрофон на телефоне теперь работают одновременно: это два отдельных сервиса. Если включить их вместе, приложение предупредит, что возможно эхо.

Запасной способ подключения для разработчиков — отладка по USB: на компьютере «Подключить по USB» → «Через отладку по USB». Нужны включённая отладка на телефоне и adb на компьютере.
