# Bluetooth Battery

Bluetooth Battery is a Windows 11 tray app for connected Bluetooth accessories. The portable x64 executable bundles .NET and runs under your Windows account.

Run BluetoothBattery.exe and click its battery-shaped icon to reopen the panel. Windows may put the icon under the tray arrow. You can drag it onto the taskbar to keep it visible. Use the × beside Refresh, press Escape, or click outside to dismiss the panel. Right-click the tray icon and choose Exit Bluetooth Battery to quit.

Use the **Disconnect** icon beside a connected audio device to disconnect it directly. The **Bluetooth settings** gear beside other connected devices opens Windows Bluetooth settings.

Expand **Other devices** to see paired devices that are disconnected. **Connect** requests a reconnect for compatible Bluetooth audio or Low Energy accessories. The **Settings** action opens Windows Bluetooth settings when the app has no direct connection method for that device.

Windows controls tray icon visibility in **Settings → Personalization → Taskbar → Other system tray icons**. Enable **Bluetooth Battery** to keep its icon beside Quick Settings.

The app watches for Windows Bluetooth connection changes and subscribes to battery notifications where accessories support them. It checks fallback sources every 30 seconds. Opening the panel shows the current reading immediately. Click Refresh for a fresh read. After the first reading, a five-second corner notification and sound mark a drop to 20% or less, charging start, confirmed charge completion, charger unplugging, and connection or disconnection. Click the × on a notification to dismiss it immediately. The tray icon gives low battery priority over charging, then full charge while plugged in. It follows the Windows system light, dark, and contrast settings.

Percentages come from the Bluetooth battery information Windows exposes or from a readable Bluetooth Low Energy Battery Service. An accessory that provides a readable Battery Level Status with the Charging state gets a pulsing lightning symbol when Windows animations are enabled. ACCENTUM Wireless supplies explicit charging and completion states through the Sennheiser GAIA service. If a device has no explicit completion status, the app treats 95% or more as complete during a confirmed charging session with a current external-power reading. Connection and battery freshness depend on the accessory and Bluetooth driver.

## Build from source

Use the .NET 10 SDK on Windows. From this folder, run:

```powershell
dotnet run --project BluetoothBattery.csproj
dotnet publish BluetoothBattery.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish
```

[Windows notification area](https://learn.microsoft.com/en-us/windows/win32/shell/notification-area) · [Microsoft Bluetooth battery guidelines](https://learn.microsoft.com/en-us/windows-hardware/design/accessory-guidelines/bluetooth-accessory-guidelines/bluetooth-accessory-guidelines-battery-profiles-services)



[Sennheiser GAIA protocol reference](https://github.com/xndbogdan/sennheiser-control/blob/main/PROTOCOL.md#43-battery--power-feature-3)








