Imports System.IO
Imports System.Management
Imports System.Runtime.InteropServices
Imports System.Security.Cryptography
Imports System.Text.Json
Imports System.Text.Json.Serialization
Imports Microsoft.Win32.SafeHandles

Public NotInheritable Class PhysicalDiskInfo
    Public Property Index As Integer
    Public Property DeviceId As String
    Public Property Model As String
    Public Property SerialNumber As String
    Public Property InterfaceType As String
    Public Property MediaType As String
    Public Property SizeBytes As Long
    Public Property BytesPerSector As Integer
    Public Property Geometry As DiskGeometryInfo

    Public Overrides Function ToString() As String
        Dim description = If(String.IsNullOrWhiteSpace(Model), "Disco fisico", Model.Trim())
        Return $"{DeviceId} - {description} ({FormatBytes(SizeBytes)})"
    End Function

    Private Shared Function FormatBytes(bytes As Long) As String
        Dim units = {"B", "KB", "MB", "GB", "TB", "PB"}
        Dim value = CDbl(bytes)
        Dim unit = 0
        While value >= 1024 AndAlso unit < units.Length - 1
            value /= 1024
            unit += 1
        End While
        Return $"{value:N2} {units(unit)}"
    End Function
End Class

Public NotInheritable Class DiskGeometryInfo
    Public Property TotalCylinders As Long
    Public Property TotalHeads As Long
    Public Property TotalSectors As Long
    Public Property TotalTracks As Long
    Public Property TracksPerCylinder As Long
    Public Property SectorsPerTrack As Long
End Class

Public NotInheritable Class ForensicAcquisitionResult
    Public Property Succeeded As Boolean
    Public Property ImagePath As String
    Public Property ReportPath As String
    Public Property ExpectedBytes As Long
    Public Property AcquiredBytes As Long
    Public Property BadSectorCount As Long
    Public Property Sha256 As String
    Public Property VerifiedBytes As Long
    Public Property VerificationSha256 As String
    Public Property VerificationSucceeded As Boolean
    Public Property FailureMessage As String
End Class

Public NotInheritable Class ForensicDiskAcquisition
    Private Const GenericRead As UInteger = &H80000000UI
    Private Const FileShareRead As UInteger = 1
    Private Const FileShareWrite As UInteger = 2
    Private Const OpenExisting As UInteger = 3
    Private Const FileFlagSequentialScan As UInteger = &H8000000UI
    Private Const FileFlagOverlapped As UInteger = &H40000000UI
    Private Const DesiredChunkSize As Integer = 8 * 1024 * 1024

    <DllImport("kernel32.dll", CharSet:=CharSet.Auto, SetLastError:=True)>
    Private Shared Function CreateFile(
        fileName As String,
        desiredAccess As UInteger,
        shareMode As UInteger,
        securityAttributes As IntPtr,
        creationDisposition As UInteger,
        flagsAndAttributes As UInteger,
        templateFile As IntPtr) As SafeFileHandle
    End Function

    Public Shared Function EnumeratePhysicalDisks() As List(Of PhysicalDiskInfo)
        Dim disks As New List(Of PhysicalDiskInfo)
        Using searcher As New ManagementObjectSearcher(
            "SELECT Index, DeviceID, Model, SerialNumber, InterfaceType, MediaType, Size, BytesPerSector, " &
            "TotalCylinders, TotalHeads, TotalSectors, TotalTracks, TracksPerCylinder, SectorsPerTrack FROM Win32_DiskDrive")
            For Each item As ManagementObject In searcher.Get()
                disks.Add(New PhysicalDiskInfo With {
                    .Index = CInt(SafeLong(item, "Index")),
                    .DeviceId = SafeString(item, "DeviceID"),
                    .Model = SafeString(item, "Model"),
                    .SerialNumber = SafeString(item, "SerialNumber"),
                    .InterfaceType = SafeString(item, "InterfaceType"),
                    .MediaType = SafeString(item, "MediaType"),
                    .SizeBytes = SafeLong(item, "Size"),
                    .BytesPerSector = CInt(Math.Max(512L, SafeLong(item, "BytesPerSector"))),
                    .Geometry = New DiskGeometryInfo With {
                        .TotalCylinders = SafeLong(item, "TotalCylinders"),
                        .TotalHeads = SafeLong(item, "TotalHeads"),
                        .TotalSectors = SafeLong(item, "TotalSectors"),
                        .TotalTracks = SafeLong(item, "TotalTracks"),
                        .TracksPerCylinder = SafeLong(item, "TracksPerCylinder"),
                        .SectorsPerTrack = SafeLong(item, "SectorsPerTrack")
                    }
                })
            Next
        End Using
        Return disks.OrderBy(Function(item) item.DeviceId, StringComparer.OrdinalIgnoreCase).ToList()
    End Function

    Public Shared Async Function AcquireAsync(
        disk As PhysicalDiskInfo,
        imagePath As String,
        progress As IProgress(Of ForensicAcquisitionProgress)) As Task(Of ForensicAcquisitionResult)

        If disk Is Nothing OrElse String.IsNullOrWhiteSpace(disk.DeviceId) Then
            Throw New ArgumentException("Nessun disco sorgente valido.", NameOf(disk))
        End If
        If String.IsNullOrWhiteSpace(imagePath) Then
            Throw New ArgumentException("Nessun percorso immagine valido.", NameOf(imagePath))
        End If
        If disk.SizeBytes <= 0 Then
            Throw New InvalidDataException("Il disco selezionato ha dimensione nulla o sconosciuta.")
        End If
        If IsDestinationOnSourceDisk(imagePath, disk) Then
            Throw New InvalidOperationException(
                "La destinazione si trova sul disco sorgente. Selezionare un supporto fisicamente distinto per evitare alterazioni durante l'acquisizione.")
        End If

        Dim startedUtc = DateTimeOffset.UtcNow
        Dim reportPath = imagePath & ".forensic-report.json"
        Dim result As New ForensicAcquisitionResult With {
            .ImagePath = imagePath,
            .ReportPath = reportPath,
            .ExpectedBytes = disk.SizeBytes
        }
        Dim badRegions As New List(Of ForensicBadRegion)

        Try
            Dim destinationDirectory = Path.GetDirectoryName(Path.GetFullPath(imagePath))
            If Not String.IsNullOrWhiteSpace(destinationDirectory) Then Directory.CreateDirectory(destinationDirectory)

            Using deviceHandle = CreateFile(
                disk.DeviceId, GenericRead, FileShareRead Or FileShareWrite, IntPtr.Zero,
                OpenExisting, FileFlagSequentialScan Or FileFlagOverlapped, IntPtr.Zero)
                If deviceHandle.IsInvalid Then
                    Throw New IOException(
                        $"Impossibile aprire {disk.DeviceId}. Errore Win32: {Marshal.GetLastWin32Error()}")
                End If

                Using source As New FileStream(deviceHandle, FileAccess.Read, Math.Max(disk.BytesPerSector, 4096), True),
                      target As New FileStream(imagePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1024 * 1024, FileOptions.SequentialScan),
                      sha = SHA256.Create()
                    Dim sectorSize = NormalizeSectorSize(disk.BytesPerSector)
                    Dim chunkSize = (DesiredChunkSize \ sectorSize) * sectorSize
                    If chunkSize = 0 Then chunkSize = sectorSize
                    Dim buffer(chunkSize - 1) As Byte
                    Dim zeroSector(sectorSize - 1) As Byte
                    Dim offset As Long = 0
                    Dim lastPercent = -1

                    While offset < disk.SizeBytes
                        Dim requested = CInt(Math.Min(CLng(buffer.Length), disk.SizeBytes - offset))
                        Dim valid = 0
                        Dim chunkFailed = False
                        Try
                            source.Position = offset
                            valid = Await source.ReadAsync(buffer, 0, requested)
                            chunkFailed = valid <> requested
                        Catch ex As IOException
                            chunkFailed = True
                        End Try

                        If Not chunkFailed Then
                            Await WriteAndHashAsync(target, sha, buffer, 0, requested)
                        Else
                            Dim sectorOffset = 0
                            While sectorOffset < requested
                                Dim bytesToProcess = Math.Min(sectorSize, requested - sectorOffset)
                                Dim sectorData = buffer
                                Dim succeeded = False
                                Try
                                    source.Position = offset + sectorOffset
                                    Dim count = 0
                                    While count < bytesToProcess
                                        Dim read = Await source.ReadAsync(sectorData, sectorOffset + count, bytesToProcess - count)
                                        If read <= 0 Then Exit While
                                        count += read
                                    End While
                                    succeeded = count = bytesToProcess
                                Catch ex As IOException
                                    succeeded = False
                                End Try

                                If succeeded Then
                                    Await WriteAndHashAsync(target, sha, sectorData, sectorOffset, bytesToProcess)
                                Else
                                    Dim zeroLength = bytesToProcess
                                    Dim zeroData = If(zeroLength = zeroSector.Length, zeroSector, New Byte(zeroLength - 1) {})
                                    Await WriteAndHashAsync(target, sha, zeroData, 0, zeroLength)
                                    AddBadRegion(badRegions, offset + sectorOffset, zeroLength, sectorSize, "Lettura fallita; settore sostituito con zeri")
                                End If
                                sectorOffset += bytesToProcess
                            End While
                        End If

                        offset += requested
                        Dim percent = CInt(Math.Min(100, (offset * 100L) \ disk.SizeBytes))
                        If percent <> lastPercent Then
                            lastPercent = percent
                            progress?.Report(New ForensicAcquisitionProgress(offset, disk.SizeBytes, badRegions.Sum(Function(region) region.SectorCount)))
                        End If
                    End While

                    target.Flush(True)
                    sha.TransformFinalBlock(Array.Empty(Of Byte)(), 0, 0)
                    result.Sha256 = ToHex(sha.Hash)
                    result.AcquiredBytes = target.Length
                    Dim verification = Await VerifyImageAsync(target, disk.SizeBytes)
                    result.VerifiedBytes = verification.VerifiedBytes
                    result.VerificationSha256 = verification.Sha256
                    result.VerificationSucceeded =
                        result.VerifiedBytes = result.AcquiredBytes AndAlso
                        result.AcquiredBytes = disk.SizeBytes AndAlso
                        String.Equals(result.Sha256, result.VerificationSha256, StringComparison.OrdinalIgnoreCase)
                    result.BadSectorCount = badRegions.Sum(Function(region) region.SectorCount)
                    result.Succeeded = result.VerificationSucceeded
                    If Not result.Succeeded Then
                        result.FailureMessage =
                            "La verifica SHA-256 o la lunghezza dell'immagine non corrisponde ai byte acquisiti."
                    End If
                End Using
            End Using
        Catch ex As Exception
            result.Succeeded = False
            result.FailureMessage = ex.Message
            If File.Exists(imagePath) Then result.AcquiredBytes = New FileInfo(imagePath).Length
        End Try

        result.BadSectorCount = badRegions.Sum(Function(region) region.SectorCount)
        Try
            result.ReportPath = WriteReport(result, disk, startedUtc, DateTimeOffset.UtcNow, badRegions)
        Catch ex As Exception
            result.Succeeded = False
            result.FailureMessage = If(
                String.IsNullOrWhiteSpace(result.FailureMessage),
                "Impossibile creare il report forense: " & ex.Message,
                result.FailureMessage & Environment.NewLine &
                "Impossibile creare il report forense: " & ex.Message)
        End Try
        Return result
    End Function

    Private Shared Function IsDestinationOnSourceDisk(imagePath As String, disk As PhysicalDiskInfo) As Boolean
        Dim driveRoot = Path.GetPathRoot(Path.GetFullPath(imagePath))
        If String.IsNullOrWhiteSpace(driveRoot) OrElse
           driveRoot.StartsWith("\\", StringComparison.Ordinal) Then Return False
        Dim driveId = driveRoot.TrimEnd("\"c, "/"c)
        If driveId.Length <> 2 OrElse driveId(1) <> ":"c Then Return False

        Try
            Dim partitionQuery =
                $"ASSOCIATORS OF {{Win32_LogicalDisk.DeviceID='{driveId}'}} " &
                "WHERE AssocClass=Win32_LogicalDiskToPartition ResultClass=Win32_DiskPartition"
            Using partitions As New ManagementObjectSearcher(partitionQuery)
                For Each partition As ManagementObject In partitions.Get()
                    Dim partitionId = partition("DeviceID").ToString()
                    Dim diskQuery =
                        $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partitionId}'}} " &
                        "WHERE AssocClass=Win32_DiskDriveToDiskPartition ResultClass=Win32_DiskDrive"
                    Using drives As New ManagementObjectSearcher(diskQuery)
                        For Each drive As ManagementObject In drives.Get()
                            Dim driveIndex As Long
                            If Long.TryParse(If(drive("Index")?.ToString(), ""), driveIndex) AndAlso
                               driveIndex = disk.Index Then
                                Return True
                            End If
                        Next
                    End Using
                Next
            End Using
        Catch ex As ManagementException
            ' If the topology cannot be queried, acquisition still proceeds for non-standard storage adapters.
        End Try
        Return False
    End Function

    Private Shared Async Function WriteAndHashAsync(
        target As Stream,
        hash As HashAlgorithm,
        data As Byte(),
        offset As Integer,
        count As Integer) As Task
        hash.TransformBlock(data, offset, count, Nothing, 0)
        Await target.WriteAsync(data, offset, count)
    End Function

    Private Shared Async Function VerifyImageAsync(
        image As Stream,
        expectedBytes As Long) As Task(Of (VerifiedBytes As Long, Sha256 As String))

        image.Position = 0
        Using verificationHash = SHA256.Create()
            Dim buffer(1024 * 1024 - 1) As Byte
            Dim verifiedBytes As Long = 0
            While verifiedBytes < expectedBytes
                Dim requested = CInt(Math.Min(CLng(buffer.Length), expectedBytes - verifiedBytes))
                Dim bytesRead = 0
                Dim read = Await image.ReadAsync(buffer, bytesRead, requested)
                If read <= 0 Then Exit While
                bytesRead += read
                verificationHash.TransformBlock(buffer, 0, bytesRead, Nothing, 0)
                verifiedBytes += bytesRead
            End While
            verificationHash.TransformFinalBlock(Array.Empty(Of Byte)(), 0, 0)
            Return (verifiedBytes, ToHex(verificationHash.Hash))
        End Using
    End Function

    Private Shared Sub AddBadRegion(
        regions As List(Of ForensicBadRegion),
        offset As Long,
        length As Integer,
        sectorSize As Integer,
        note As String)
        Dim sectorStart = offset
        Dim last = regions.LastOrDefault()
        If last IsNot Nothing AndAlso last.ByteOffset + last.ByteLength = sectorStart Then
            last.ByteLength += length
            last.SectorCount += Math.Max(1L, CLng(Math.Ceiling(length / CDbl(Math.Max(1, sectorSize)))))
        Else
            regions.Add(New ForensicBadRegion With {
                .ByteOffset = sectorStart,
                .ByteLength = length,
                .SectorCount = Math.Max(1L, CLng(Math.Ceiling(length / CDbl(Math.Max(1, sectorSize))))),
                .BytesPerSector = sectorSize,
                .Action = note
            })
        End If
    End Sub

    Private Shared Function WriteReport(
        result As ForensicAcquisitionResult,
        disk As PhysicalDiskInfo,
        startedUtc As DateTimeOffset,
        completedUtc As DateTimeOffset,
        badRegions As List(Of ForensicBadRegion)) As String

        Dim report As New ForensicAcquisitionReport With {
            .ReportVersion = 1,
            .Tool = $"ISO back - copia fisica / {Environment.MachineName}",
            .StartedUtc = startedUtc,
            .CompletedUtc = completedUtc,
            .DurationSeconds = Math.Max(0, (completedUtc - startedUtc).TotalSeconds),
            .Source = disk,
            .Image = result.ImagePath,
            .ImageSha256 = result.Sha256,
            .ExpectedBytes = result.ExpectedBytes,
            .AcquiredBytes = result.AcquiredBytes,
            .Verification = New ForensicVerificationReport With {
                .Succeeded = result.VerificationSucceeded,
                .ExpectedBytes = result.ExpectedBytes,
                .VerifiedBytes = result.VerifiedBytes,
                .AcquisitionSha256 = result.Sha256,
                .ImageSha256 = result.VerificationSha256
            },
            .Completed = result.Succeeded,
            .BadSectorCount = result.BadSectorCount,
            .BadRegions = badRegions,
            .FailureMessage = result.FailureMessage,
            .Notes = "L'acquisizione mantiene la corrispondenza offset-per-offset. I settori illeggibili sono stati sostituiti con byte 00 ed elencati in badRegions."
        }
        File.WriteAllText(
            result.ReportPath,
            JsonSerializer.Serialize(report, New JsonSerializerOptions With {.WriteIndented = True}))
        Return result.ReportPath
    End Function

    Private Shared Function NormalizeSectorSize(value As Integer) As Integer
        If value <= 0 Then Return 512
        Return If(value Mod 512 = 0, value, 512)
    End Function

    Private Shared Function ToHex(bytes As Byte()) As String
        Return If(bytes Is Nothing, Nothing, Convert.ToHexString(bytes).ToLowerInvariant())
    End Function

    Private Shared Function SafeString(item As ManagementBaseObject, name As String) As String
        Return If(item(name) Is Nothing, "", item(name).ToString().Trim())
    End Function

    Private Shared Function SafeLong(item As ManagementBaseObject, name As String) As Long
        If item(name) Is Nothing Then Return 0
        Dim value As Long
        Return If(Long.TryParse(item(name).ToString(), value), value, 0)
    End Function
End Class

Public NotInheritable Class ForensicAcquisitionProgress
    Public ReadOnly Property AcquiredBytes As Long
    Public ReadOnly Property TotalBytes As Long
    Public ReadOnly Property BadSectorCount As Long
    Public ReadOnly Property Percent As Integer
        Get
            Return CInt(If(TotalBytes = 0, 0, Math.Min(100, (AcquiredBytes * 100L) \ TotalBytes)))
        End Get
    End Property

    Public Sub New(acquiredBytes As Long, totalBytes As Long, badSectorCount As Long)
        Me.AcquiredBytes = acquiredBytes
        Me.TotalBytes = totalBytes
        Me.BadSectorCount = badSectorCount
    End Sub
End Class

Public NotInheritable Class ForensicBadRegion
    Public Property ByteOffset As Long
    Public Property ByteLength As Long
    Public Property SectorCount As Long
    <JsonIgnore>
    Public Property BytesPerSector As Integer
    Public Property Action As String
End Class

Public NotInheritable Class ForensicAcquisitionReport
    Public Property ReportVersion As Integer
    Public Property Tool As String
    Public Property StartedUtc As DateTimeOffset
    Public Property CompletedUtc As DateTimeOffset
    Public Property DurationSeconds As Double
    Public Property Source As PhysicalDiskInfo
    Public Property Image As String
    Public Property ImageSha256 As String
    Public Property ExpectedBytes As Long
    Public Property AcquiredBytes As Long
    Public Property Verification As ForensicVerificationReport
    Public Property Completed As Boolean
    Public Property BadSectorCount As Long
    Public Property BadRegions As List(Of ForensicBadRegion)
    Public Property FailureMessage As String
    Public Property Notes As String
End Class

Public NotInheritable Class ForensicVerificationReport
    Public Property Succeeded As Boolean
    Public Property ExpectedBytes As Long
    Public Property VerifiedBytes As Long
    Public Property AcquisitionSha256 As String
    Public Property ImageSha256 As String
End Class
