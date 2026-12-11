$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Devices.Enumeration.DeviceInformation,Windows.Devices.Enumeration,ContentType=WindowsRuntime]
$null = [Windows.Devices.Bluetooth.BluetoothLEDevice,Windows.Devices.Bluetooth,ContentType=WindowsRuntime]
$null = [Windows.Devices.Bluetooth.GenericAttributeProfile.GattDeviceService,Windows.Devices.Bluetooth,ContentType=WindowsRuntime]
$null = [Windows.Storage.Streams.DataReader,Windows.Storage.Streams,ContentType=WindowsRuntime]
$asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
} | Select-Object -First 1
function Await($operation, [type]$type) {
    $task = $asTask.MakeGenericMethod($type).Invoke($null, @($operation))
    if (!$task.Wait(2000)) { $operation.Cancel(); throw 'Timeout' }
    return ,$task.Result
}
$selector = [Windows.Devices.Bluetooth.BluetoothLEDevice]::GetDeviceSelectorFromPairingState($true)
$properties = [string[]]@('System.Devices.Aep.Bluetooth.Le.Appearance.Category')
$devices = Await ([Windows.Devices.Enumeration.DeviceInformation]::FindAllAsync($selector, $properties)) ([Windows.Devices.Enumeration.DeviceInformationCollection])
foreach ($device in $devices) {
    $category = $device.Properties[$properties[0]]
    if ($category -ne 15 -and $device.Name -notmatch 'mouse|keyboard|鼠标|键盘|M650|A98') { continue }
    $percent = ''
    $ble = $null
    try {
        $ble = Await ([Windows.Devices.Bluetooth.BluetoothLEDevice]::FromIdAsync($device.Id)) ([Windows.Devices.Bluetooth.BluetoothLEDevice])
        if ($ble) {
            $services = Await ($ble.GetGattServicesForUuidAsync([guid]'0000180f-0000-1000-8000-00805f9b34fb')) ([Windows.Devices.Bluetooth.GenericAttributeProfile.GattDeviceServicesResult,Windows.Devices.Bluetooth,ContentType=WindowsRuntime])
            foreach ($service in $services.Services) {
                try {
                    $chars = Await ($service.GetCharacteristicsForUuidAsync([guid]'00002a19-0000-1000-8000-00805f9b34fb')) ([Windows.Devices.Bluetooth.GenericAttributeProfile.GattCharacteristicsResult,Windows.Devices.Bluetooth,ContentType=WindowsRuntime])
                    foreach ($char in $chars.Characteristics) {
                        $value = Await ($char.ReadValueAsync([Windows.Devices.Bluetooth.BluetoothCacheMode]::Uncached)) ([Windows.Devices.Bluetooth.GenericAttributeProfile.GattReadResult,Windows.Devices.Bluetooth,ContentType=WindowsRuntime])
                        if ($value.Status -eq 'Success' -and $value.Value.Length -eq 1) {
                            $reader = [Windows.Storage.Streams.DataReader]::FromBuffer($value.Value)
                            try { $byte = $reader.ReadByte(); if ($byte -le 100) { $percent = [string]$byte } } finally { $reader.Dispose() }
                        }
                    }
                } finally { $service.Dispose() }
            }
        }
    } catch {} finally { if ($ble) { $ble.Dispose() } }
    $name = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($device.Name))
    $id = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($device.Id))
    Write-Output "$id|$name|$percent"
}
