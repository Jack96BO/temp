Imports System.IO
Imports System.Runtime.InteropServices
Imports System.Text

Public NotInheritable Class ApfsVolumeInfo
    Public ReadOnly Property Index As Integer
    Public ReadOnly Property Name As String
    Public ReadOnly Property SizeBytes As Long
    Public ReadOnly Property IsLocked As Boolean

    Public Sub New(index As Integer, name As String, sizeBytes As Long, isLocked As Boolean)
        Me.Index = index
        Me.Name = name
        Me.SizeBytes = sizeBytes
        Me.IsLocked = isLocked
    End Sub
End Class

Public NotInheritable Class ApfsEntryInfo
    Public ReadOnly Property Name As String
    Public ReadOnly Property Path As String
    Public ReadOnly Property IsDirectory As Boolean
    Public ReadOnly Property SizeBytes As Long

    Public Sub New(name As String, path As String, isDirectory As Boolean, sizeBytes As Long)
        Me.Name = name
        Me.Path = path
        Me.IsDirectory = isDirectory
        Me.SizeBytes = sizeBytes
    End Sub
End Class

Public NotInheritable Class ApfsNativeFileSystem
    Private Const FileModeTypeMask As UShort = &HF000US
    Private Const FileModeDirectory As UShort = &H4000US
    Private Const MaximumReadSize As Integer = 1024 * 1024

    Public Shared Function DescribeVolumes(
        containerPath As String,
        containerOffset As Long) As List(Of ApfsVolumeInfo)

        Using session As New NativeSession(containerPath, containerOffset)
            Dim volumeCount = session.GetVolumeCount()
            Dim result As New List(Of ApfsVolumeInfo)(volumeCount)
            For index = 0 To volumeCount - 1
                Using volume As New NativeVolume(session, index)
                    result.Add(New ApfsVolumeInfo(
                        index,
                        volume.GetName(),
                        volume.GetSize(),
                        volume.IsLocked()))
                End Using
            Next
            Return result
        End Using
    End Function

    Public Shared Function EnumerateChildren(
        containerPath As String,
        containerOffset As Long,
        volumeIndex As Integer,
        directoryPath As String) As List(Of ApfsEntryInfo)

        Using session As New NativeSession(containerPath, containerOffset)
            Using volume As New NativeVolume(session, volumeIndex)
                volume.ThrowIfLocked()
                Using directory = NativeEntry.Open(volume, directoryPath)
                    Dim result As New List(Of ApfsEntryInfo)
                    Dim childCount = directory.GetChildCount()
                    For index = 0 To childCount - 1
                        Using child = directory.GetChild(index)
                            Dim name = child.GetName()
                            Dim path = CombinePath(directoryPath, name)
                            result.Add(New ApfsEntryInfo(
                                name,
                                path,
                                child.IsDirectory(),
                                child.GetSize()))
                        End Using
                    Next
                    Return result
                End Using
            End Using
        End Using
    End Function

    Public Shared Function GetFileLength(
        containerPath As String,
        containerOffset As Long,
        volumeIndex As Integer,
        filePath As String) As Long

        Using stream = OpenFile(containerPath, containerOffset, volumeIndex, filePath)
            Return stream.Length
        End Using
    End Function

    Public Shared Function ReadPrefix(
        containerPath As String,
        containerOffset As Long,
        volumeIndex As Integer,
        filePath As String,
        maximumBytes As Long) As Byte()

        Using stream = OpenFile(containerPath, containerOffset, volumeIndex, filePath)
            Dim length = CInt(Math.Min(maximumBytes, Math.Max(0L, stream.Length)))
            If length = 0 Then Return Array.Empty(Of Byte)()
            Dim buffer(length - 1) As Byte
            Dim offset = 0
            While offset < length
                Dim read = stream.Read(buffer, offset, length - offset)
                If read = 0 Then Exit While
                offset += read
            End While
            If offset <> buffer.Length Then Array.Resize(buffer, offset)
            Return buffer
        End Using
    End Function

    Public Shared Function OpenFile(
        containerPath As String,
        containerOffset As Long,
        volumeIndex As Integer,
        filePath As String) As Stream

        Return New ApfsReadStream(containerPath, containerOffset, volumeIndex, filePath)
    End Function

    Private Shared Function CombinePath(parentPath As String, childName As String) As String
        If String.Equals(parentPath, "/", StringComparison.Ordinal) Then Return "/" & childName
        Return parentPath.TrimEnd("/"c) & "/" & childName
    End Function

    Private Shared Function ToUtf16Units(value As String) As UShort()
        Dim bytes = Encoding.Unicode.GetBytes(value)
        If bytes.Length = 0 Then Return Array.Empty(Of UShort)()
        Dim result(bytes.Length \ 2 - 1) As UShort
        Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length)
        Return result
    End Function

    Private Shared Function FromUtf16Units(value As UShort()) As String
        Dim length = value.Length
        While length > 0 AndAlso value(length - 1) = 0
            length -= 1
        End While
        If length = 0 Then Return ""
        Dim bytes(length * 2 - 1) As Byte
        Buffer.BlockCopy(value, 0, bytes, 0, bytes.Length)
        Return Encoding.Unicode.GetString(bytes)
    End Function

    Private Shared Sub ThrowIfFailed(result As Integer, errorPointer As IntPtr, operation As String)
        If result = 1 Then Return
        Dim message = TakeErrorMessage(errorPointer)
        If String.IsNullOrWhiteSpace(message) Then message = $"Codice nativo {result}."
        Throw New IOException($"APFS: {operation} non riuscita. {message}")
    End Sub

    Private Shared Function TakeErrorMessage(errorPointer As IntPtr) As String
        If errorPointer = IntPtr.Zero Then Return Nothing
        Try
            Dim buffer(4095) As Byte
            Dim length = NativeMethods.fsapfs_error_message(errorPointer, buffer, New UIntPtr(CUInt(buffer.Length)))
            If length <= 0 Then Return Nothing
            Return Encoding.UTF8.GetString(buffer, 0, Math.Min(length, buffer.Length)).Trim()
        Finally
            NativeMethods.fsapfs_error_free(errorPointer)
        End Try
    End Function

    Private NotInheritable Class NativeSession
        Implements IDisposable

        Private nativeHandle As IntPtr

        Public Sub New(containerPath As String, containerOffset As Long)
            If RuntimeInformation.ProcessArchitecture <> Architecture.X64 Then
                Throw New PlatformNotSupportedException("Il lettore APFS incluso richiede Windows x64.")
            End If
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_session_open(containerPath, containerOffset, nativeHandle, errorPointer)
            ThrowIfFailed(result, errorPointer, "apertura del contenitore")
        End Sub

        Public Function GetVolumeCount() As Integer
            Dim count = 0
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_session_get_number_of_volumes(nativeHandle, count, errorPointer)
            ThrowIfFailed(result, errorPointer, "enumerazione dei volumi")
            Return count
        End Function

        Public ReadOnly Property Handle As IntPtr
            Get
                Return nativeHandle
            End Get
        End Property

        Public Sub Dispose() Implements IDisposable.Dispose
            If nativeHandle = IntPtr.Zero Then Return
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_session_close(nativeHandle, errorPointer)
            nativeHandle = IntPtr.Zero
            ThrowIfFailed(result, errorPointer, "chiusura del contenitore")
        End Sub
    End Class

    Private NotInheritable Class NativeVolume
        Implements IDisposable

        Private nativeHandle As IntPtr

        Public Sub New(session As NativeSession, index As Integer)
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_session_get_volume(session.Handle, index, nativeHandle, errorPointer)
            ThrowIfFailed(result, errorPointer, $"apertura del volume {index + 1}")
        End Sub

        Public ReadOnly Property Handle As IntPtr
            Get
                Return nativeHandle
            End Get
        End Property

        Public Function IsLocked() As Boolean
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_volume_is_locked(nativeHandle, errorPointer)
            If result < 0 Then ThrowIfFailed(result, errorPointer, "verifica della cifratura")
            Return result = 1
        End Function

        Public Sub ThrowIfLocked()
            If IsLocked() Then Throw New UnauthorizedAccessException(
                "Il volume APFS è cifrato/bloccato. La password o la recovery key non è stata fornita.")
        End Sub

        Public Function GetName() As String
            Dim size As UIntPtr
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_volume_get_utf16_name_size(nativeHandle, size, errorPointer)
            ThrowIfFailed(result, errorPointer, "lettura del nome del volume")
            If size.ToUInt64() = 0 Then Return "Volume APFS senza nome"
            Dim name(CInt(size.ToUInt64()) - 1) As UShort
            errorPointer = IntPtr.Zero
            result = NativeMethods.fsapfs_volume_get_utf16_name(nativeHandle, name, size, errorPointer)
            ThrowIfFailed(result, errorPointer, "lettura del nome del volume")
            Return FromUtf16Units(name)
        End Function

        Public Function GetSize() As Long
            Dim size As ULong
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_volume_get_size(nativeHandle, size, errorPointer)
            ThrowIfFailed(result, errorPointer, "lettura della dimensione del volume")
            Return If(size > CLng(Long.MaxValue), Long.MaxValue, CLng(size))
        End Function

        Public Sub Dispose() Implements IDisposable.Dispose
            If nativeHandle = IntPtr.Zero Then Return
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_volume_free(nativeHandle, errorPointer)
            nativeHandle = IntPtr.Zero
            ThrowIfFailed(result, errorPointer, "chiusura del volume")
        End Sub
    End Class

    Private NotInheritable Class NativeEntry
        Implements IDisposable

        Private handle As IntPtr

        Private Sub New(handle As IntPtr)
            Me.handle = handle
        End Sub

        Public Shared Function Open(volume As NativeVolume, path As String) As NativeEntry
            Dim entryHandle = IntPtr.Zero
            Dim errorPointer = IntPtr.Zero
            Dim result As Integer
            If String.Equals(path, "/", StringComparison.Ordinal) Then
                result = NativeMethods.fsapfs_volume_get_root_directory(
                    volume.Handle, entryHandle, errorPointer)
            Else
                Dim pathUnits = ToUtf16Units(path)
                result = NativeMethods.fsapfs_volume_get_entry_by_utf16_path(
                    volume.Handle, pathUnits, New UIntPtr(CUInt(pathUnits.Length)), entryHandle, errorPointer)
            End If
            ThrowIfFailed(result, errorPointer, $"apertura di '{path}'")
            Return New NativeEntry(entryHandle)
        End Function

        Public Function GetName() As String
            Dim size As UIntPtr
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_entry_get_utf16_name_size(handle, size, errorPointer)
            ThrowIfFailed(result, errorPointer, "lettura del nome")
            If size.ToUInt64() = 0 Then Return ""
            Dim name(CInt(size.ToUInt64()) - 1) As UShort
            errorPointer = IntPtr.Zero
            result = NativeMethods.fsapfs_entry_get_utf16_name(handle, name, size, errorPointer)
            ThrowIfFailed(result, errorPointer, "lettura del nome")
            Return FromUtf16Units(name)
        End Function

        Public Function IsDirectory() As Boolean
            Dim mode As UShort
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_entry_get_mode(handle, mode, errorPointer)
            ThrowIfFailed(result, errorPointer, "lettura del tipo di file")
            Return (mode And FileModeTypeMask) = FileModeDirectory
        End Function

        Public Function GetSize() As Long
            Dim size As ULong
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_entry_get_size(handle, size, errorPointer)
            ThrowIfFailed(result, errorPointer, "lettura della dimensione")
            Return If(size > CLng(Long.MaxValue), Long.MaxValue, CLng(size))
        End Function

        Public Function GetChildCount() As Integer
            Dim count = 0
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_entry_get_child_count(handle, count, errorPointer)
            ThrowIfFailed(result, errorPointer, "enumerazione della cartella")
            Return count
        End Function

        Public Function GetChild(index As Integer) As NativeEntry
            Dim childHandle = IntPtr.Zero
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_entry_get_child(
                handle, index, childHandle, errorPointer)
            ThrowIfFailed(result, errorPointer, $"lettura dell'elemento {index + 1}")
            Return New NativeEntry(childHandle)
        End Function

        Public Function Read(buffer As Byte(), offset As Long, count As Integer) As Integer
            If count <= 0 Then Return 0
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_entry_read(
                handle, buffer, New UIntPtr(CUInt(Math.Min(count, buffer.Length))), offset, errorPointer)
            If result.ToInt64() < 0 Then ThrowIfFailed(result.ToInt32(), errorPointer, $"lettura all'offset {offset}")
            Return result.ToInt32()
        End Function

        Public Sub Dispose() Implements IDisposable.Dispose
            If handle = IntPtr.Zero Then Return
            Dim errorPointer = IntPtr.Zero
            Dim result = NativeMethods.fsapfs_entry_free(handle, errorPointer)
            handle = IntPtr.Zero
            ThrowIfFailed(result, errorPointer, "chiusura dell'elemento")
        End Sub
    End Class

    Private NotInheritable Class ApfsReadStream
        Inherits Stream

        Private ReadOnly session As NativeSession
        Private ReadOnly volume As NativeVolume
        Private ReadOnly entry As NativeEntry
        Private ReadOnly fileLength As Long
        Private currentPosition As Long

        Public Sub New(
            containerPath As String,
            containerOffset As Long,
            volumeIndex As Integer,
            filePath As String)

            Try
                session = New NativeSession(containerPath, containerOffset)
                volume = New NativeVolume(session, volumeIndex)
                volume.ThrowIfLocked()
                entry = NativeEntry.Open(volume, filePath)
                If entry.IsDirectory() Then
                    Throw New IOException("La voce APFS selezionata è una cartella.")
                End If
                fileLength = entry.GetSize()
            Catch
                Dispose(True)
                Throw
            End Try
        End Sub

        Public Overrides ReadOnly Property CanRead As Boolean
            Get
                Return True
            End Get
        End Property

        Public Overrides ReadOnly Property CanSeek As Boolean
            Get
                Return True
            End Get
        End Property

        Public Overrides ReadOnly Property CanWrite As Boolean
            Get
                Return False
            End Get
        End Property

        Public Overrides ReadOnly Property Length As Long
            Get
                Return fileLength
            End Get
        End Property

        Public Overrides Property Position As Long
            Get
                Return currentPosition
            End Get
            Set(value As Long)
                Seek(value, SeekOrigin.Begin)
            End Set
        End Property

        Public Overrides Function Read(buffer As Byte(), offset As Integer, count As Integer) As Integer
            If buffer Is Nothing Then Throw New ArgumentNullException(NameOf(buffer))
            If offset < 0 OrElse count < 0 OrElse offset + count > buffer.Length Then
                Throw New ArgumentOutOfRangeException()
            End If
            Dim requested = CInt(Math.Min(count, Math.Min(CLng(MaximumReadSize), fileLength - currentPosition)))
            If requested <= 0 Then Return 0
            Dim nativeBuffer(requested - 1) As Byte
            Dim bytesRead = entry.Read(nativeBuffer, currentPosition, requested)
            If bytesRead > 0 Then
                Array.Copy(nativeBuffer, 0, buffer, offset, bytesRead)
                currentPosition += bytesRead
            End If
            Return bytesRead
        End Function

        Public Overrides Function Seek(offset As Long, origin As SeekOrigin) As Long
            Dim newPosition = If(origin = SeekOrigin.Begin, offset, 0L)
            If origin = SeekOrigin.Current Then
                newPosition = currentPosition + offset
            ElseIf origin = SeekOrigin.End Then
                newPosition = fileLength + offset
            ElseIf origin <> SeekOrigin.Begin Then
                Throw New ArgumentOutOfRangeException(NameOf(origin))
            End If
            If newPosition < 0 Then Throw New IOException("Offset negativo non valido.")
            currentPosition = newPosition
            Return currentPosition
        End Function

        Public Overrides Sub Flush()
        End Sub

        Public Overrides Sub SetLength(value As Long)
            Throw New NotSupportedException()
        End Sub

        Public Overrides Sub Write(buffer As Byte(), offset As Integer, count As Integer)
            Throw New NotSupportedException()
        End Sub

        Protected Overrides Sub Dispose(disposing As Boolean)
            If disposing Then
                entry?.Dispose()
                volume?.Dispose()
                session?.Dispose()
            End If
            MyBase.Dispose(disposing)
        End Sub
    End Class

    Private NotInheritable Class NativeMethods
        Private Const LibraryName As String = "libfsapfs.dll"

        Private Sub New()
        End Sub

        <DllImport(LibraryName, CharSet:=CharSet.Unicode, EntryPoint:="fsapfs_session_open")>
        Public Shared Function fsapfs_session_open(
            <MarshalAs(UnmanagedType.LPWStr)> filename As String,
            offset As Long,
            ByRef session As IntPtr,
            ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_session_close")>
        Public Shared Function fsapfs_session_close(ByRef session As IntPtr, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_session_get_number_of_volumes")>
        Public Shared Function fsapfs_session_get_number_of_volumes(
            session As IntPtr, ByRef count As Integer, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_session_get_volume")>
        Public Shared Function fsapfs_session_get_volume(
            session As IntPtr, index As Integer, ByRef volume As IntPtr, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_volume_free")>
        Public Shared Function fsapfs_volume_free(ByRef volume As IntPtr, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_volume_is_locked")>
        Public Shared Function fsapfs_volume_is_locked(
            volume As IntPtr, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_volume_get_size")>
        Public Shared Function fsapfs_volume_get_size(
            volume As IntPtr, ByRef size As ULong, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_volume_get_utf16_name_size")>
        Public Shared Function fsapfs_volume_get_utf16_name_size(
            volume As IntPtr, ByRef size As UIntPtr, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_volume_get_utf16_name")>
        Public Shared Function fsapfs_volume_get_utf16_name(
            volume As IntPtr,
            <MarshalAs(UnmanagedType.LPArray)> name As UShort(),
            size As UIntPtr,
            ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_volume_get_root_directory")>
        Public Shared Function fsapfs_volume_get_root_directory(
            volume As IntPtr, ByRef entry As IntPtr, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_volume_get_entry_by_utf16_path")>
        Public Shared Function fsapfs_volume_get_entry_by_utf16_path(
            volume As IntPtr,
            <MarshalAs(UnmanagedType.LPArray)> path As UShort(),
            pathLength As UIntPtr,
            ByRef entry As IntPtr,
            ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_entry_free")>
        Public Shared Function fsapfs_entry_free(ByRef entry As IntPtr, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_entry_get_utf16_name_size")>
        Public Shared Function fsapfs_entry_get_utf16_name_size(
            entry As IntPtr, ByRef size As UIntPtr, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_entry_get_utf16_name")>
        Public Shared Function fsapfs_entry_get_utf16_name(
            entry As IntPtr,
            <MarshalAs(UnmanagedType.LPArray)> name As UShort(),
            size As UIntPtr,
            ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_entry_get_mode")>
        Public Shared Function fsapfs_entry_get_mode(
            entry As IntPtr, ByRef mode As UShort, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_entry_get_size")>
        Public Shared Function fsapfs_entry_get_size(
            entry As IntPtr, ByRef size As ULong, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_entry_get_child_count")>
        Public Shared Function fsapfs_entry_get_child_count(
            entry As IntPtr, ByRef count As Integer, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_entry_get_child")>
        Public Shared Function fsapfs_entry_get_child(
            entry As IntPtr, index As Integer, ByRef child As IntPtr, ByRef [error] As IntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_entry_read")>
        Public Shared Function fsapfs_entry_read(
            entry As IntPtr,
            <MarshalAs(UnmanagedType.LPArray)> buffer As Byte(),
            size As UIntPtr,
            offset As Long,
            ByRef [error] As IntPtr) As IntPtr
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_error_message")>
        Public Shared Function fsapfs_error_message(
            [error] As IntPtr,
            <MarshalAs(UnmanagedType.LPArray)> buffer As Byte(),
            size As UIntPtr) As Integer
        End Function

        <DllImport(LibraryName, EntryPoint:="fsapfs_error_free")>
        Public Shared Sub fsapfs_error_free(ByRef [error] As IntPtr)
        End Sub
    End Class
End Class
