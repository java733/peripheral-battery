$ErrorActionPreference = 'Stop'
function Write-Reading($id, $name, $percent, $kind) {
    $encodedId = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($id))
    $encodedName = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($name))
    Write-Output "$encodedId|$encodedName|$percent|$kind"
}

Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Devices.Enumeration.DeviceInformation,Windows.Devices.Enumeration,ContentType=WindowsRuntime]
$null = [Windows.Devices.Bluetooth.BluetoothDevice,Windows.Devices.Bluetooth,ContentType=WindowsRuntime]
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
function ConnectedEndpoints($selector, [string[]]$properties) {
    $kind = [Windows.Devices.Enumeration.DeviceInformationKind]::AssociationEndpoint
    $operation = [Windows.Devices.Enumeration.DeviceInformation]::FindAllAsync($selector, $properties, $kind)
    Await $operation ([Windows.Devices.Enumeration.DeviceInformationCollection])
}

function Get-EndpointAddress($endpoint) {
    $reported = $endpoint.Properties['System.Devices.Aep.DeviceAddress']
    if ($reported) {
        $address = ([string]$reported).Replace(':', '').ToUpperInvariant()
        if ($address -match '^[0-9A-F]{12}$') { return $address }
    }

    # Some connected endpoints omit the requested property but include the remote address in the ID.
    if ($endpoint.Id -match '((?:[0-9A-F]{2}:){5}[0-9A-F]{2})$') {
        return $Matches[1].Replace(':', '').ToUpperInvariant()
    }
}

# Windows stores Classic Bluetooth battery data on some Hands-Free profiles.
$classicBattery = @{}
try {
    $selector = [Windows.Devices.Bluetooth.BluetoothDevice]::GetDeviceSelectorFromConnectionStatus(
        [Windows.Devices.Bluetooth.BluetoothConnectionStatus]::Connected)
    $classicEndpoints = ConnectedEndpoints $selector @('System.Devices.Aep.DeviceAddress')
    $connected = @{}
    foreach ($endpoint in $classicEndpoints) {
        $address = Get-EndpointAddress $endpoint
        if ($address -match '^[0-9A-F]{12}$') { $connected[$address] = $true }
    }
    $nodes = if ($connected.Count -gt 0) { @(Get-PnpDevice -PresentOnly -ErrorAction Stop | Where-Object {
        $_.InstanceId -match '^BTHENUM\\(?:DEV_|\{000011(?:08|0B|1E|1F)-)'
    }) }
    $audioNames = @{}
    $byAddress = @{}
    foreach ($node in $nodes) {
        if ($node.InstanceId -notmatch '([0-9A-F]{12})(?:_C[0-9A-F]{8})?$') { continue }
        $address = $Matches[1].ToUpperInvariant()
        if (!$connected.ContainsKey($address)) { continue }
        if (!$byAddress.ContainsKey($address)) { $byAddress[$address] = @() }
        $byAddress[$address] += $node
        if ($node.InstanceId -notlike 'BTHENUM\DEV_*' -and $node.FriendlyName -and !$audioNames.ContainsKey($address)) {
            $audioNames[$address] = $node.FriendlyName -replace '\s+Hands-Free(?: AG)?$', ''
        }
    }
    foreach ($address in $audioNames.Keys) {
        $group = $byAddress[$address]
        $root = $group | Where-Object { $_.InstanceId -like 'BTHENUM\DEV_*' -and $_.FriendlyName } | Select-Object -First 1
        $name = if ($root) { $root.FriendlyName } else { $audioNames[$address] }
        $percent = ''
        $sources = $group | Sort-Object { if ($_.InstanceId -match '^BTHENUM\\\{000011(?:1E|1F|08)-') { 0 } else { 1 } }
        foreach ($node in $sources) {
            $property = Get-PnpDeviceProperty -InstanceId $node.InstanceId -KeyName '{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2' -ErrorAction SilentlyContinue
            [int]$level = 0
            if ($property -and [int]::TryParse([string]$property.Data, [ref]$level) -and $level -ge 0 -and $level -le 100) {
                $percent = [string]$level
                break
            }
        }
        $classicBattery[$address] = [pscustomobject]@{ Name = $name; Percent = $percent }
    }
} catch {}

try {
    $selector = [Windows.Devices.Bluetooth.BluetoothLEDevice]::GetDeviceSelectorFromConnectionStatus(
        [Windows.Devices.Bluetooth.BluetoothConnectionStatus]::Connected)
    $properties = [string[]]@('System.Devices.Aep.Bluetooth.Le.Appearance.Category', 'System.Devices.Aep.DeviceAddress')
    $devices = ConnectedEndpoints $selector $properties
    foreach ($device in $devices) {
        $category = $device.Properties[$properties[0]]
        $isAudio = $device.Name -match 'headset|headphones|earbuds|耳机|(?:WH|WF)-1000XM\d'
        if (!$isAudio -and $category -ne 15 -and $device.Name -notmatch 'mouse|keyboard|鼠标|键盘|M650|A98') { continue }
        $address = Get-EndpointAddress $device
        if ($address -and $classicBattery.ContainsKey($address) -and $classicBattery[$address].Percent -ne '') { continue }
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
        if ($address -and $classicBattery.ContainsKey($address)) {
            if ($percent -ne '') { $classicBattery[$address].Percent = $percent }
        } else {
            $kind = if ($isAudio) { 'audio' } else { 'device' }
            Write-Reading $device.Id $device.Name $percent $kind
        }
    }
} finally {
    foreach ($address in $classicBattery.Keys) {
        $headset = $classicBattery[$address]
        Write-Reading "classic:$address" $headset.Name $headset.Percent 'audio'
    }
}
