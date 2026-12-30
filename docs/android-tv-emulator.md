# Android TV x86_64

Для эмулятора с основной ABI `x86_64` используйте нативный APK. В Android TV API 36 при запуске ARM64 через `libndk_translation` наблюдался SIGILL до ответа клиента. Наличие `arm64-v8a` второй строкой в списке ABI и успешная установка APK сами по себе не подтверждают запуск.

## Сборка

Нужны .NET SDK по global.json, workload Android, JDK и Android SDK. В каталоге `amneziageo-android/AmneziaGeo.Android.Engine/native/x86_64` нужны актуальные библиотеки обоих движков. Их подготовка выполняется сценарием `amneziageo-android/tools/build-engine-android.ps1`. Запускайте команды из корня клиента. В примере указан номер локальной сборки. Для следующей проверки обновления увеличьте последнее число.

```powershell
$version = '2.3.1.8'
.\amneziageo-android\tools\build-apk.ps1 -TvEmulator -Version $version
$apk = ".\amneziageo-android\tools\dist\AmneziaGeo-$version-android-x64.apk"
```

По умолчанию сохраняется оптимизация Release. Сценарий включает консоль ADB, выбирает ключ отладки Android SDK, исключает URL обновления и проверяет ABI, AmneziaWG и Xray в APK. Канал публикации в этом режиме запрещён. Тестовые APK собирайте на одной машине с тем же отладочным ключом.

## Проверка

Используйте запущенный тестовый AVD со свободным временным диском. Сверьте номер эмулятора по `adb devices`, имя AVD и первую ABI перед установкой. Пример для `emulator-5590`.

```powershell
$tv = 'emulator-5590'
adb -s $tv emu avd name
adb -s $tv shell getprop ro.product.cpu.abilist
adb -s $tv install -r $apk
adb -s $tv shell dumpsys package org.amneziageo.android | Select-String 'primaryCpuAbi|versionName'
adb -s $tv shell "am broadcast -a org.amneziageo.android.CLI -n org.amneziageo.android/.CliReceiver --es cmd '--json status'"
```

Ожидаются `primaryCpuAbi=x86_64`, версия сборки, `result=0` и статус в JSON. Повторите после холодного старта и после установки следующей версии поверх. Не прикладывайте к отчёту полный JSON с данными пользователя. При ошибке подписи сохраните установленное приложение и повторите на чистом тестовом диске. Откат и удаление данных для проверки обновления не подходят.

## Отдельная проверка ARM64

Для устройства с основной ABI `arm64-v8a` используйте подписанный Test `android-arm64.apk`. Сверьте подпись и возрастающий versionCode, установите обновление поверх и повторите запрос статуса. Проверьте прежние профили, запуск TUN и ответ контрольного узла. На физическом телевизоре дополнительно проверьте запуск из ТВ-меню и навигацию пультом. Успех на ARM64-телефоне подтверждает только телефонную проверку.
