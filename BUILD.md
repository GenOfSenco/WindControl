# Сборка WindControl

Понадобятся Windows, .NET SDK, пакет разработчика .NET Framework 4.8 и Microsoft Edge WebView2 Runtime. SDK получает WebView2 из NuGet. [Пакет разработчика .NET Framework 4.8](https://dotnet.microsoft.com/en-us/download/dotnet-framework/net48) · [WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/)

```powershell
dotnet build .\WindControl.csproj -c Release
```

Готовый EXE появится в `bin\Release\net48\WindControl.exe`.

## Первая проверка

Чтобы посмотреть карту с тестовыми данными, запустите клиент с отдельным профилем.

```powershell
Start-Process .\bin\Release\net48\WindControl.exe -ArgumentList '--demo','a','--root',('"' + (Join-Path $PWD 'artifacts\demo') + '"')
```

Запустите собранный EXE на каждом компьютере. На одном выберите **Создать сеть**. Через центральную сферу откройте **Сеть → Пригласить**. На втором компьютере выберите **Ввести код**, затем одобрите его в заявках владельца.

```powershell
Start-Process .\bin\Release\net48\WindControl.exe
```

## Проверка кадров рабочего стола

```powershell
$testRoot = Join-Path $PWD ('artifacts\desktop-test-' + [guid]::NewGuid().ToString('N'))
$test = Start-Process .\bin\Release\net48\WindControl.exe -ArgumentList '--test-desktop-video','--root',('"' + $testRoot + '"') -Wait -PassThru
Get-Content (Join-Path $testRoot 'desktop-video-test.txt')
if ($test.ExitCode -ne 0) { throw 'Проверка рабочего стола завершилась с ошибкой.' }
```

В сборку из исходников не встроены адрес сервера, профиль, ключ выпуска и установщик Microsoft. Установите WebView2 Runtime через Microsoft, если он ещё отсутствует. [Модель доступа](SECURITY.md)
