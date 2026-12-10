Imports System.Collections.ObjectModel
Imports System.Globalization
Imports System.IO
Imports System.Reflection
Imports System.Runtime.InteropServices
Imports System.Security.Cryptography
Imports System.Threading.Tasks
Imports System.Windows
Imports System.Windows.Controls
Imports System.Windows.Input
Imports System.Windows.Media
Imports System.Windows.Media.Imaging
Imports DiscUtils
Imports DiscUtils.Fat
Imports DiscUtils.HfsPlus
Imports DiscUtils.Iso9660
Imports DiscUtils.Ntfs
Imports DiscUtils.Partitions
Imports DiscUtils.Streams
Imports DiscUtils.Setup
Imports Microsoft.Data.Sqlite
Imports Microsoft.Win32
Imports SkiaSharp
Imports Forms = System.Windows.Forms

Public Class TriageWindow
    Inherits Window

    Private Const MaxPreviewBytes As Long = 64L * 1024L * 1024L
    Private Const MaxGalleryItems As Integer = 120
    Private Const MaxHistoryEntries As Integer = 100000
    Private Shared ReadOnly FileSystemAssemblyNames As String() = {
        "DiscUtils.Ntfs",
        "DiscUtils.Fat",
        "DiscUtils.ExFat",
        "DiscUtils.Ext",
        "DiscUtils.Btrfs",
        "DiscUtils.Xfs",
        "DiscUtils.HfsPlus",
        "DiscUtils.ReFs",
        "DiscUtils.Udf",
        "DiscUtils.SquashFs",
        "DiscUtils.Iso9660"
    }
    Private Shared fileSystemAssembliesRegistered As Boolean

    Private Shared ReadOnly ImageExtensions As New HashSet(Of String)(
        {".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".ico", ".heic", ".heif", ".avif" },
        StringComparer.OrdinalIgnoreCase)

    Private Shared ReadOnly TextExtensions As New HashSet(Of String)(
        {".txt", ".log", ".csv", ".json", ".xml", ".html", ".htm", ".ini", ".cfg", ".config", ".sql", ".md", ".reg", ".ps1", ".bat", ".vbs", ".js", ".css", ".yaml", ".yml"},
        StringComparer.OrdinalIgnoreCase)

    Private sourceKind As TriageSourceKind = TriageSourceKind.None
    Private sourcePath As String
    Private ReadOnly initialDiskPath As String
    Private ReadOnly historyItems As New ObservableCollection(Of BrowserHistoryItem)
    Private historyView As CollectionView
    Private busy As Boolean

    Public Sub New()
        Me.New(Nothing)
    End Sub

    Public Sub New(initialDiskPath As String)
        Me.initialDiskPath = initialDiskPath
        InitializeComponent()
        historyView = TryCast(CollectionViewSource.GetDefaultView(historyItems), CollectionView)
        HistoryGrid.ItemsSource = historyView

        AddHandler OpenImageButton.Click, AddressOf OpenImage_Click
        AddHandler OpenFolderButton.Click, AddressOf OpenFolder_Click
        AddHandler UseDiskButton.Click, AddressOf UseDisk_Click
        AddHandler RefreshButton.Click, Async Sub() Await LoadSourceAsync()
        AddHandler IndexHistoryButton.Click, Async Sub() Await IndexBrowserHistoryAsync()
        AddHandler ExportButton.Click, AddressOf ExportSelected_Click
        AddHandler FileTree.SelectedItemChanged, Async Sub() Await ShowSelectionAsync()
        AddHandler TreeSearchBox.TextChanged, AddressOf TreeSearch_TextChanged
        AddHandler HistorySearchBox.TextChanged, AddressOf HistorySearch_TextChanged
        AddHandler HistoryGrid.MouseDoubleClick, AddressOf HistoryGrid_MouseDoubleClick

        UseDiskButton.IsEnabled = Not String.IsNullOrWhiteSpace(initialDiskPath)
        If Not String.IsNullOrWhiteSpace(initialDiskPath) Then
            SetSource(initialDiskPath, TriageSourceKind.PhysicalDisk)
            AddHandler Loaded, Async Sub() Await LoadSourceAsync()
        End If
    End Sub

    Private Async Sub OpenImage_Click(sender As Object, e As RoutedEventArgs)
        Dim dialog As New OpenFileDialog With {
            .Filter = "Immagini disco (*.iso;*.img;*.raw;*.dd;*.bin;*.apfs;*.vhd;*.vhdx)|*.iso;*.img;*.raw;*.dd;*.bin;*.apfs;*.vhd;*.vhdx|Tutti i file|*.*",
            .Title = "Seleziona un'immagine disco"
        }
        If dialog.ShowDialog() = True Then
            SetSource(dialog.FileName, TriageSourceKind.DiskImage)
            Await LoadSourceAsync()
        End If
    End Sub

    Private Async Sub OpenFolder_Click(sender As Object, e As RoutedEventArgs)
        Using dialog As New Forms.FolderBrowserDialog With {
            .Description = "Seleziona una cartella, un'unità montata o un punto di mount"
        }
            If dialog.ShowDialog() = Forms.DialogResult.OK Then
                SetSource(dialog.SelectedPath, TriageSourceKind.Directory)
                Await LoadSourceAsync()
            End If
        End Using
    End Sub

    Private Async Sub UseDisk_Click(sender As Object, e As RoutedEventArgs)
        If String.IsNullOrWhiteSpace(initialDiskPath) Then Return
        SetSource(initialDiskPath, TriageSourceKind.PhysicalDisk)
        Await LoadSourceAsync()
    End Sub

    Private Sub SetSource(path As String, kind As TriageSourceKind)
        sourcePath = path
        sourceKind = kind
        SourcePathBox.Text = $"{kind}: {path}"
    End Sub

    Private Async Function LoadSourceAsync() As Task
        If busy OrElse sourceKind = TriageSourceKind.None Then Return
        SetBusy(True, "Apertura sorgente...")
        FileTree.Items.Clear()
        GalleryPanel.Children.Clear()
        historyItems.Clear()
        ClearPreview()
        Await Task.Yield()
        Try
            Dim roots = BuildRoots()
            For Each root In roots
                FileTree.Items.Add(root)
            Next
            StatusText.Text = $"Sorgente aperta: {roots.Count} filesystem/radice rilevati."
        Catch ex As Exception
            StatusText.Text = $"Apertura non riuscita: {ex.Message}"
        Finally
            SetBusy(False)
        End Try
    End Function

    Private Function BuildRoots() As List(Of TreeViewItem)
        Return BuildRootDescriptors().Select(Function(root) CreateNode(root.Key, True, root.Value)).ToList()
    End Function

    Private Function BuildRootDescriptors() As List(Of KeyValuePair(Of TriageNode, String))
        Dim roots As New List(Of KeyValuePair(Of TriageNode, String))
        If sourceKind = TriageSourceKind.Directory Then
            If Not Directory.Exists(sourcePath) Then Throw New DirectoryNotFoundException(sourcePath)
            roots.Add(New KeyValuePair(Of TriageNode, String)(
                New TriageNode(sourcePath, True, -1, sourcePath, TriageSourceKind.Directory),
                Path.GetFileName(sourcePath.TrimEnd("\"c, "/"c))))
            Return roots
        End If
        If Not File.Exists(sourcePath) AndAlso sourceKind = TriageSourceKind.DiskImage Then
            Throw New FileNotFoundException("Immagine non trovata", sourcePath)
        End If

        If IsIsoImage() Then
            roots.Add(New KeyValuePair(Of TriageNode, String)(
                New TriageNode(sourcePath, True, -2, "\", sourceKind),
                "ISO 9660 / Joliet"))
            Return roots
        End If

        Using stream As New FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
            Dim directFs = TryOpenFileSystem(stream)
            If directFs IsNot Nothing Then
                directFs.Dispose()
                roots.Add(New KeyValuePair(Of TriageNode, String)(
                    New TriageNode(sourcePath, True, -1, "\", sourceKind),
                    "Filesystem diretto"))
                Return roots
            End If
            stream.Position = 0

            Dim directApfsVolumes = TryDescribeApfsVolumes(0)
            If directApfsVolumes.Count > 0 Then
                For Each apfsVolume In directApfsVolumes
                    roots.Add(New KeyValuePair(Of TriageNode, String)(
                        New TriageNode(
                            sourcePath, True, apfsVolume.Index, "/", sourceKind,
                            TriageFileSystemBackend.Apfs, 0),
                        $"{apfsVolume.Name} - {FormatSize(apfsVolume.SizeBytes)} " &
                        If(apfsVolume.IsLocked, "(APFS cifrato/bloccato)", "(APFS)")))
                Next
                Return roots
            End If

            Dim disk As New DiscUtils.Raw.Disk(stream, Ownership.None)
            Dim volumes = New VolumeManager(disk).GetLogicalVolumes().ToList()
            For i As Integer = 0 To volumes.Count - 1
                Dim volume = volumes(i)
                Dim volumeLabel = $"Volume {i + 1} - {FormatSize(volume.Length)}"
                Using volumeStream = volume.Open()
                    Dim fs = TryOpenFileSystem(volumeStream)
                    If fs IsNot Nothing Then
                        volumeLabel &= $" ({fs.FriendlyName})"
                        fs.Dispose()
                        roots.Add(New KeyValuePair(Of TriageNode, String)(
                            New TriageNode(sourcePath, True, i, "\", sourceKind),
                            volumeLabel))
                    Else
                        Dim apfsOffset = GetPhysicalOffset(volume)
                        Dim apfsVolumes = TryDescribeApfsVolumes(apfsOffset)
                        If apfsVolumes.Count > 0 Then
                            For Each apfsVolume In apfsVolumes
                                roots.Add(New KeyValuePair(Of TriageNode, String)(
                                    New TriageNode(
                                        sourcePath, True, apfsVolume.Index, "/", sourceKind,
                                        TriageFileSystemBackend.Apfs, apfsOffset),
                                    $"Volume {i + 1}.{apfsVolume.Index + 1} - " &
                                    $"{apfsVolume.Name} - {FormatSize(apfsVolume.SizeBytes)} " &
                                    If(apfsVolume.IsLocked, "(APFS cifrato/bloccato)", "(APFS)")))
                            Next
                        Else
                            volumeLabel &= " (filesystem non riconosciuto)"
                            roots.Add(New KeyValuePair(Of TriageNode, String)(
                                New TriageNode(sourcePath, True, i, "\", sourceKind),
                                volumeLabel))
                        End If
                    End If
                End Using
            Next

            If roots.Count = 0 Then
                For Each apfsVolume In TryDescribeApfsVolumes(0)
                    roots.Add(New KeyValuePair(Of TriageNode, String)(
                        New TriageNode(
                            sourcePath, True, apfsVolume.Index, "/", sourceKind,
                            TriageFileSystemBackend.Apfs, 0),
                        $"{apfsVolume.Name} - {FormatSize(apfsVolume.SizeBytes)} " &
                        If(apfsVolume.IsLocked, "(APFS cifrato/bloccato)", "(APFS)")))
                Next
            End If
        End Using

        If roots.Count = 0 Then Throw New InvalidDataException("Nessun filesystem supportato o partizione leggibile rilevato.")
        Return roots
    End Function

    Private Shared Function GetPhysicalOffset(volume As VolumeInfo) As Long
        Dim geometry = volume.PhysicalGeometry
        Return volume.PhysicalStartSector * CLng(If(geometry.HasValue, geometry.Value.BytesPerSector, 512))
    End Function

    Private Function TryDescribeApfsVolumes(containerOffset As Long) As List(Of ApfsVolumeInfo)
        Try
            Return ApfsNativeFileSystem.DescribeVolumes(sourcePath, containerOffset)
        Catch ex As IOException
            Return New List(Of ApfsVolumeInfo)()
        Catch ex As DllNotFoundException
            Throw New FileNotFoundException(
                "Il componente APFS nativo non è presente accanto all'applicazione.", "libfsapfs.dll", ex)
        Catch ex As BadImageFormatException
            Throw New PlatformNotSupportedException(
                "Il componente APFS incluso non è compatibile con l'architettura del processo.", ex)
        End Try
    End Function

    Private Function IsIsoImage() As Boolean
        If Not String.Equals(Path.GetExtension(sourcePath), ".iso", StringComparison.OrdinalIgnoreCase) Then Return False
        Using stream As New FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read)
            Try
                Using cd As New CDReader(stream, True)
                    Return True
                End Using
            Catch
                Return False
            End Try
        End Using
    End Function

    Private Function CreateNode(nodeInfo As TriageNode, isDirectory As Boolean,
                               Optional displayName As String = Nothing) As TreeViewItem
        Dim name = If(displayName, nodeInfo.DisplayName)
        Dim item As New TreeViewItem With {
            .Header = name,
            .Tag = nodeInfo,
            .Foreground = If(isDirectory, Brushes.LightSkyBlue, Brushes.WhiteSmoke)
        }
        If isDirectory Then item.Items.Add(New TreeViewItem With {.Header = "Caricamento...", .Tag = Nothing})
        AddHandler item.Expanded, AddressOf TreeItem_Expanded
        Return item
    End Function

    Private Sub TreeItem_Expanded(sender As Object, e As RoutedEventArgs)
        Dim item = TryCast(sender, TreeViewItem)
        If item Is Nothing OrElse item.Items.Count <> 1 Then Return
        Dim placeholder = TryCast(item.Items(0), TreeViewItem)
        If placeholder Is Nothing OrElse placeholder.Tag IsNot Nothing Then Return
        item.Items.Clear()
        Dim info = TryCast(item.Tag, TriageNode)
        If info Is Nothing Then Return
        Try
            Dim children = LoadChildren(info)
            For Each child In children
                item.Items.Add(child)
            Next
            If item.Items.Count = 0 Then item.Items.Add(New TreeViewItem With {.Header = "(vuota)", .Tag = New Object()})
            Dim fileCount = children.Where(Function(x) Not DirectCast(x.Tag, TriageNode).IsDirectory).Count()
            If fileCount > 0 AndAlso Equals(item, FileTree.SelectedItem) Then
                Dim galleryTask = LoadGalleryAsync(info)
            End If
        Catch ex As Exception
            item.Items.Add(New TreeViewItem With {.Header = $"Errore: {ex.Message}", .Foreground = Brushes.Salmon, .Tag = New Object()})
        End Try
    End Sub

    Private Function LoadChildren(parent As TriageNode) As List(Of TreeViewItem)
        Return EnumerateChildren(parent).Select(
            Function(child) CreateNode(child, child.IsDirectory)).ToList()
    End Function

    Private Function EnumerateChildren(parent As TriageNode) As List(Of TriageNode)
        Dim result As New List(Of TriageNode)
        If parent.SourceKind = TriageSourceKind.Directory Then
            If Not Directory.Exists(parent.InternalPath) Then Return result
            Try
                For Each directoryPath In Directory.EnumerateDirectories(parent.InternalPath).OrderBy(Function(p) Path.GetFileName(p))
                    result.Add(New TriageNode(sourcePath, True, -1, directoryPath, TriageSourceKind.Directory))
                Next
                For Each filePath In Directory.EnumerateFiles(parent.InternalPath).OrderBy(Function(p) Path.GetFileName(p))
                    result.Add(New TriageNode(sourcePath, False, -1, filePath, TriageSourceKind.Directory))
                Next
            Catch ex As IOException
                Throw New IOException($"Impossibile leggere {parent.DisplayName}: {ex.Message}", ex)
            End Try
            Return result
        End If

        If parent.FileSystemBackend = TriageFileSystemBackend.Apfs Then
            For Each child In ApfsNativeFileSystem.EnumerateChildren(
                parent.ContainerPath, parent.ContainerOffset, parent.VolumeIndex, parent.InternalPath).
                OrderBy(Function(item) Not item.IsDirectory).
                ThenBy(Function(item) item.Name, StringComparer.OrdinalIgnoreCase)
                result.Add(New TriageNode(
                    sourcePath, child.IsDirectory, parent.VolumeIndex, child.Path, parent.SourceKind,
                    TriageFileSystemBackend.Apfs, parent.ContainerOffset))
            Next
            Return result
        End If

        Using handle = OpenFileSystem(parent)
            Dim basePath = parent.InternalPath
            For Each directoryPath In SafeEnumerate(Function() handle.FileSystem.GetDirectories(basePath)).OrderBy(Function(p) FsName(p))
                result.Add(New TriageNode(sourcePath, True, parent.VolumeIndex, directoryPath, parent.SourceKind))
            Next
            For Each filePath In SafeEnumerate(Function() handle.FileSystem.GetFiles(basePath)).OrderBy(Function(p) FsName(p))
                result.Add(New TriageNode(sourcePath, False, parent.VolumeIndex, filePath, parent.SourceKind))
            Next
        End Using
        Return result
    End Function

    Private Shared Function SafeEnumerate(factory As Func(Of IEnumerable(Of String))) As IEnumerable(Of String)
        Try
            Return factory().ToList()
        Catch ex As Exception
            Throw New IOException($"Enumerazione fallita: {ex.Message}", ex)
        End Try
    End Function

    Private Function OpenFileSystem(node As TriageNode) As TriageFileSystemHandle
        Dim stream As New FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
        Try
            Dim volumeIndex = node.VolumeIndex
            If volumeIndex = -2 Then
                Dim cd As DiscFileSystem = New CDReader(stream, True)
                Return New TriageFileSystemHandle(stream, cd)
            End If

            If volumeIndex < 0 Then
                Dim directFs = TryOpenFileSystem(stream)
                If directFs IsNot Nothing Then Return New TriageFileSystemHandle(stream, directFs)
                Throw New InvalidDataException("Filesystem diretto non riconosciuto.")
            End If

            Dim disk As New DiscUtils.Raw.Disk(stream, Ownership.None)
            Dim volume = New VolumeManager(disk).GetLogicalVolumes().ElementAt(volumeIndex)
            Dim volumeStream = volume.Open()
            Dim fs = TryOpenFileSystem(volumeStream)
            If fs Is Nothing Then
                volumeStream.Dispose()
                Throw New InvalidDataException($"Filesystem del volume {volumeIndex + 1} non supportato o non riconosciuto.")
            End If
            Return New TriageFileSystemHandle(stream, fs, volumeStream)
        Catch
            stream.Dispose()
            Throw
        End Try
    End Function

    Private Shared Function TryOpenFileSystem(stream As Stream) As DiscFileSystem
        RegisterFileSystemAssemblies()
        For Each fileSystemInfo In FileSystemManager.DetectFileSystems(stream)
            stream.Position = 0
            Try
                Return fileSystemInfo.Open(stream)
            Catch
            End Try
        Next
        Return Nothing
    End Function

    Private Shared Sub RegisterFileSystemAssemblies()
        SyncLock FileSystemAssemblyNames
            If fileSystemAssembliesRegistered Then Return
            For Each assemblyName In FileSystemAssemblyNames
                SetupHelper.RegisterAssembly(Assembly.Load(assemblyName))
            Next
            fileSystemAssembliesRegistered = True
        End SyncLock
    End Sub

    Private Async Function ShowSelectionAsync() As Task
        Dim selected = TryCast(FileTree.SelectedItem, TreeViewItem)
        Dim info As TriageNode = Nothing
        If selected IsNot Nothing Then info = TryCast(selected.Tag, TriageNode)
        ClearPreview()
        If info Is Nothing Then Return
        SelectedPathText.Text = info.DisplayPath
        MetadataText.Text = If(info.IsDirectory, "Cartella", "Lettura metadati...")
        If info.IsDirectory Then
            Await LoadGalleryAsync(info)
            Return
        End If

        Try
            Dim length = Await Task.Run(Function() GetFileLength(info))
            MetadataText.Text = $"File - {FormatSize(length)} - {Path.GetExtension(info.InternalPath).ToLowerInvariant()}"
            Dim extension = Path.GetExtension(info.InternalPath)
            If ImageExtensions.Contains(extension) Then
                Dim bytes = Await Task.Run(Function() ReadFileBytes(info, MaxPreviewBytes))
                FilePreviewImage.Source = CreateWpfImage(bytes)
                FilePreviewImage.MaxHeight = 620
                ImageScroll.Visibility = Visibility.Visible
                PreviewMessage.Visibility = Visibility.Collapsed
            ElseIf TextExtensions.Contains(extension) OrElse length <= 1024 * 1024 Then
                Dim bytes = Await Task.Run(Function() ReadFileBytes(info, Math.Min(length, 2L * 1024L * 1024L)))
                FilePreviewText.Text = DecodeText(bytes) & If(length > bytes.Length, Environment.NewLine & "[Preview troncata]", "")
                FilePreviewText.Visibility = Visibility.Visible
                PreviewMessage.Visibility = Visibility.Collapsed
            Else
                PreviewMessage.Text = $"Anteprima non disponibile. Usa Esporta per aprire il file esternamente.{Environment.NewLine}SHA-256: {Await Task.Run(Function() HashFile(info))}"
                PreviewMessage.Visibility = Visibility.Visible
            End If
        Catch ex As Exception
            PreviewMessage.Text = $"Impossibile creare la preview: {ex.Message}"
            PreviewMessage.Visibility = Visibility.Visible
        End Try
    End Function

    Private Sub ClearPreview()
        FilePreviewImage.Source = Nothing
        FilePreviewText.Clear()
        ImageScroll.Visibility = Visibility.Collapsed
        FilePreviewText.Visibility = Visibility.Collapsed
        PreviewMessage.Text = "Seleziona un file per la preview live"
        PreviewMessage.Visibility = Visibility.Visible
    End Sub

    Private Async Function LoadGalleryAsync(directory As TriageNode) As Task
        GalleryPanel.Children.Clear()
        GalleryCaption.Text = $"Generazione miniature: {directory.DisplayPath}"
        SetBusy(True, "Creazione miniature...")
        Try
            Dim files = Await Task.Run(Function()
                                           Return EnumerateChildren(directory).
                                               Where(Function(x) Not x.IsDirectory AndAlso ImageExtensions.Contains(Path.GetExtension(x.InternalPath))).
                                               Take(MaxGalleryItems).
                                               ToList()
                                       End Function)
            For Each file In files
                Try
                    Dim data = Await Task.Run(Function() ReadFileBytes(file, MaxPreviewBytes))
                    Dim imageSource = CreateWpfImage(data)
                    Dim border As New Border With {
                        .Width = 170, .Height = 190, .Margin = New Thickness(5),
                        .BorderBrush = New SolidColorBrush(Color.FromRgb(45, 70, 90)),
                        .BorderThickness = New Thickness(1), .Background = New SolidColorBrush(Color.FromRgb(18, 28, 39)),
                        .Tag = file, .Cursor = Cursors.Hand
                    }
                    Dim panel As New StackPanel With {.Margin = New Thickness(5)}
                    panel.Children.Add(New Image With {.Source = imageSource, .Height = 145, .Stretch = Stretch.Uniform})
                    panel.Children.Add(New TextBlock With {.Text = file.DisplayName, .TextTrimming = TextTrimming.CharacterEllipsis,
                                                           .Foreground = Brushes.LightGray, .ToolTip = file.DisplayPath})
                    border.Child = panel
                    AddHandler border.MouseLeftButtonUp,
                        Sub(s, e)
                            ShowVirtualFile(file)
                        End Sub
                    GalleryPanel.Children.Add(border)
                Catch
                End Try
            Next
            GalleryCaption.Text = $"{files.Count} immagini trovate in {directory.DisplayPath}"
        Catch ex As Exception
            GalleryCaption.Text = $"Galleria non disponibile: {ex.Message}"
        Finally
            SetBusy(False)
        End Try
    End Function

    Private Sub ShowVirtualFile(file As TriageNode)
        SelectedPathText.Text = file.DisplayPath
        Try
            Dim bytes = ReadFileBytes(file, MaxPreviewBytes)
            FilePreviewImage.Source = CreateWpfImage(bytes)
            ImageScroll.Visibility = Visibility.Visible
            FilePreviewText.Visibility = Visibility.Collapsed
            PreviewMessage.Visibility = Visibility.Collapsed
            MainTabs.SelectedIndex = 0
        Catch ex As Exception
            PreviewMessage.Text = ex.Message
            PreviewMessage.Visibility = Visibility.Visible
        End Try
    End Sub

    Private Function GetFileLength(info As TriageNode) As Long
        If info.SourceKind = TriageSourceKind.Directory Then Return New FileInfo(info.InternalPath).Length
        If info.FileSystemBackend = TriageFileSystemBackend.Apfs Then
            Return ApfsNativeFileSystem.GetFileLength(
                info.ContainerPath, info.ContainerOffset, info.VolumeIndex, info.InternalPath)
        End If
        Using handle = OpenFileSystem(info)
            Return handle.FileSystem.GetFileLength(info.InternalPath)
        End Using
    End Function

    Private Function ReadFileBytes(info As TriageNode, maxBytes As Long) As Byte()
        If info.SourceKind = TriageSourceKind.Directory Then
            Using stream = New FileStream(info.InternalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
                Return ReadPrefix(stream, maxBytes)
            End Using
        End If
        If info.FileSystemBackend = TriageFileSystemBackend.Apfs Then
            Return ApfsNativeFileSystem.ReadPrefix(
                info.ContainerPath, info.ContainerOffset, info.VolumeIndex, info.InternalPath, maxBytes)
        End If
        Using handle = OpenFileSystem(info)
            Using stream = handle.FileSystem.OpenFile(info.InternalPath, FileMode.Open, FileAccess.Read)
                Return ReadPrefix(stream, maxBytes)
            End Using
        End Using
    End Function

    Private Shared Function ReadPrefix(stream As Stream, maxBytes As Long) As Byte()
        Dim count = CInt(Math.Min(maxBytes, Math.Max(0L, stream.Length)))
        If count = 0 Then Return Array.Empty(Of Byte)()
        Dim bytes(count - 1) As Byte
        Dim offset = 0
        While offset < count
            Dim read = stream.Read(bytes, offset, count - offset)
            If read = 0 Then Exit While
            offset += read
        End While
        If offset = count Then Return bytes
        Array.Resize(bytes, offset)
        Return bytes
    End Function

    Private Shared Function CreateWpfImage(bytes As Byte()) As BitmapImage
        Using input As New SKMemoryStream(bytes)
            Using bitmap = SKBitmap.Decode(input)
                If bitmap Is Nothing Then Throw New NotSupportedException("Formato immagine non riconosciuto o danneggiato.")
                Using image = SKImage.FromBitmap(bitmap)
                    Using encoded = image.Encode(SKEncodedImageFormat.Png, 100)
                        Using memory As New MemoryStream()
                            encoded.SaveTo(memory)
                            memory.Position = 0
                            Dim result As New BitmapImage()
                            result.BeginInit()
                            result.CacheOption = BitmapCacheOption.OnLoad
                            result.StreamSource = memory
                            result.EndInit()
                            result.Freeze()
                            Return result
                        End Using
                    End Using
                End Using
            End Using
        End Using
    End Function

    Private Shared Function DecodeText(bytes As Byte()) As String
        If bytes.Length = 0 Then Return ""
        Try
            Return New System.Text.UTF8Encoding(False, True).GetString(bytes)
        Catch ex As System.Text.DecoderFallbackException
            Return System.Text.Encoding.GetEncoding(1252).GetString(bytes)
        End Try
    End Function

    Private Function HashFile(info As TriageNode) As String
        Using sha = SHA256.Create()
            If info.SourceKind = TriageSourceKind.Directory Then
                Using stream = File.Open(info.InternalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
                    Return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant()
                End Using
            End If
            If info.FileSystemBackend = TriageFileSystemBackend.Apfs Then
                Using stream = ApfsNativeFileSystem.OpenFile(
                    info.ContainerPath, info.ContainerOffset, info.VolumeIndex, info.InternalPath)
                    Return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant()
                End Using
            End If
            Using handle = OpenFileSystem(info)
                Using stream = handle.FileSystem.OpenFile(info.InternalPath, FileMode.Open, FileAccess.Read)
                    Return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant()
                End Using
            End Using
        End Using
    End Function

    Private Sub ExportSelected_Click(sender As Object, e As RoutedEventArgs)
        Dim info = TryCast(TryCast(FileTree.SelectedItem, TreeViewItem)?.Tag, TriageNode)
        If info Is Nothing OrElse info.IsDirectory Then
            StatusText.Text = "Seleziona un file da esportare."
            Return
        End If
        Dim dialog As New SaveFileDialog With {
            .FileName = info.DisplayName,
            .Title = "Esporta copia del file",
            .Filter = "Tutti i file|*.*"
        }
        If dialog.ShowDialog() <> True Then Return
        Try
            If info.SourceKind = TriageSourceKind.Directory Then
                File.Copy(info.InternalPath, dialog.FileName, True)
            Else
                If info.FileSystemBackend = TriageFileSystemBackend.Apfs Then
                    Using input = ApfsNativeFileSystem.OpenFile(
                        info.ContainerPath, info.ContainerOffset, info.VolumeIndex, info.InternalPath)
                        Using output = File.Create(dialog.FileName)
                            input.CopyTo(output)
                        End Using
                    End Using
                Else
                    Using handle = OpenFileSystem(info)
                        Using input = handle.FileSystem.OpenFile(info.InternalPath, FileMode.Open, FileAccess.Read)
                            Using output = File.Create(dialog.FileName)
                                input.CopyTo(output)
                            End Using
                        End Using
                    End Using
                End If
            End If
            StatusText.Text = $"Esportato: {dialog.FileName}"
        Catch ex As Exception
            StatusText.Text = $"Esportazione fallita: {ex.Message}"
        End Try
    End Sub

    Private Async Function IndexBrowserHistoryAsync() As Task
        If busy OrElse sourceKind = TriageSourceKind.None Then Return
        SetBusy(True, "Ricerca database cronologia...")
        historyItems.Clear()
        Try
            Dim found As List(Of BrowserHistoryItem) = Nothing
            Dim importerError As String = Nothing
            If sourceKind = TriageSourceKind.Directory Then
                Try
                    found = Await BrowsingHistoryImporter.ImportFromMountedWindowsAsync(sourcePath, MaxHistoryEntries)
                Catch ex As Exception
                    importerError = ex.Message
                End Try
            End If
            If found Is Nothing Then
                found = Await Task.Run(Function() CollectBrowserHistory())
            End If
            For Each item In found
                historyItems.Add(item)
            Next
            MainTabs.SelectedIndex = 2
            StatusText.Text = $"{historyItems.Count:N0} visite trovate. Ricerca disponibile sopra la tabella." &
                              If(String.IsNullOrWhiteSpace(importerError), "",
                                 $" BrowsingHistoryView non disponibile; usato il parser interno: {importerError}")
        Catch ex As Exception
            StatusText.Text = $"Indicizzazione cronologia fallita: {ex.Message}"
        Finally
            SetBusy(False)
        End Try
    End Function

    Private Function CollectBrowserHistory() As List(Of BrowserHistoryItem)
        Dim results As New List(Of BrowserHistoryItem)
        Dim candidates As New List(Of TriageNode)
        Dim queue As New Queue(Of TriageNode)
        For Each descriptor In BuildRootDescriptors()
            queue.Enqueue(descriptor.Key)
        Next
        Dim scanned = 0
        While queue.Count > 0 AndAlso scanned < 150000
            Dim current = queue.Dequeue()
            For Each child In EnumerateChildren(current)
                scanned += 1
                If child.IsDirectory Then
                    If Not IsExcludedHistoryDirectory(child.DisplayName) Then queue.Enqueue(child)
                ElseIf IsBrowserHistoryCandidate(child.InternalPath) Then
                    candidates.Add(child)
                End If
                If candidates.Count >= 100 Then Exit While
            Next
        End While

        For Each candidate In candidates
            Try
                Dim databasePath = CopyHistoryDatabase(candidate)
                Try
                    results.AddRange(ReadHistoryDatabase(databasePath, candidate.DisplayPath))
                    If results.Count >= MaxHistoryEntries Then
                        results = results.OrderByDescending(Function(x) x.VisitedAtRaw).Take(MaxHistoryEntries).ToList()
                        Exit For
                    End If
                Finally
                    Try : File.Delete(databasePath) : Catch : End Try
                End Try
            Catch
            End Try
        Next
        Return results.OrderByDescending(Function(x) x.VisitedAtRaw).ToList()
    End Function

    Private Function CopyHistoryDatabase(info As TriageNode) As String
        Dim target = Path.Combine(Path.GetTempPath(), $"triage-{Guid.NewGuid():N}.sqlite")
        Dim bytes = ReadFileBytes(info, 512L * 1024L * 1024L)
        File.WriteAllBytes(target, bytes)
        Return target
    End Function

    Private Shared Function ReadHistoryDatabase(path As String, source As String) As List(Of BrowserHistoryItem)
        Dim results As New List(Of BrowserHistoryItem)
        Dim connectionString = New SqliteConnectionStringBuilder With {
            .DataSource = path, .Mode = SqliteOpenMode.ReadOnly, .Pooling = False
        }.ToString()
        Using connection As New SqliteConnection(connectionString)
            connection.Open()
            Dim tables As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Using cmd = connection.CreateCommand()
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table'"
                Using reader = cmd.ExecuteReader()
                    While reader.Read()
                        tables.Add(reader.GetString(0))
                    End While
                End Using
            End Using

            Dim browser = "Chromium"
            Dim sql As String = Nothing
            If tables.Contains("moz_places") Then
                browser = "Firefox"
                sql = "SELECT url, COALESCE(title,'') title, COALESCE(last_visit_date,0) t FROM moz_places WHERE url IS NOT NULL ORDER BY last_visit_date DESC LIMIT 50000"
            ElseIf tables.Contains("history_items") Then
                browser = "Safari"
                sql = "SELECT url, COALESCE(title,'') title, COALESCE(visit_time,0) * 1000000 t FROM history_items WHERE url IS NOT NULL ORDER BY visit_time DESC LIMIT 50000"
            ElseIf tables.Contains("urls") Then
                browser = GuessChromiumBrowser(source)
                sql = "SELECT url, COALESCE(title,'') title, COALESCE(last_visit_time,0) t FROM urls WHERE url IS NOT NULL ORDER BY last_visit_time DESC LIMIT 50000"
            End If
            If sql Is Nothing Then Return results

            Using cmd = connection.CreateCommand()
                cmd.CommandText = sql
                Using reader = cmd.ExecuteReader()
                    While reader.Read()
                        Dim raw = Convert.ToInt64(reader("t"))
                        Dim visited = If(browser = "Firefox", FromUnixMicroseconds(raw),
                                     If(browser = "Safari", FromMacMicroseconds(raw), FromChromiumTime(raw)))
                        results.Add(New BrowserHistoryItem With {
                            .Browser = browser,
                            .Title = reader("title").ToString(),
                            .Url = reader("url").ToString(),
                            .Source = source,
                            .VisitedAtRaw = visited,
                            .VisitedAt = visited.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                        })
                    End While
                End Using
            End Using
        End Using
        Return results
    End Function

    Private Shared Function IsBrowserHistoryCandidate(path As String) As Boolean
        Dim name = System.IO.Path.GetFileName(path)
        Return String.Equals(name, "History", StringComparison.OrdinalIgnoreCase) OrElse
               String.Equals(name, "places.sqlite", StringComparison.OrdinalIgnoreCase) OrElse
               String.Equals(name, "History.db", StringComparison.OrdinalIgnoreCase) OrElse
               String.Equals(name, "history.db", StringComparison.OrdinalIgnoreCase) OrElse
               name.IndexOf("history", StringComparison.OrdinalIgnoreCase) >= 0 AndAlso name.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
    End Function

    Private Shared Function IsExcludedHistoryDirectory(name As String) As Boolean
        Return {"Windows", "Program Files", "Program Files (x86)", "System Volume Information", "proc", "sys", "dev", "$Recycle.Bin"}.
            Contains(name, StringComparer.OrdinalIgnoreCase)
    End Function

    Private Shared Function GuessChromiumBrowser(path As String) As String
        Dim lower = path.ToLowerInvariant()
        If lower.Contains("edge") Then Return "Edge"
        If lower.Contains("brave") Then Return "Brave"
        If lower.Contains("opera") Then Return "Opera"
        If lower.Contains("vivaldi") Then Return "Vivaldi"
        Return "Chrome/Chromium"
    End Function

    Private Shared Function FromChromiumTime(value As Long) As DateTime
        Try
            Return New DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(value * 10)
        Catch
            Return DateTime.MinValue
        End Try
    End Function

    Private Shared Function FromUnixMicroseconds(value As Long) As DateTime
        Try
            Return DateTimeOffset.FromUnixTimeMilliseconds(value \ 1000).UtcDateTime
        Catch
            Return DateTime.MinValue
        End Try
    End Function

    Private Shared Function FromMacMicroseconds(value As Long) As DateTime
        Try
            Return New DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(value * 10)
        Catch
            Return DateTime.MinValue
        End Try
    End Function

    Private Sub HistorySearch_TextChanged(sender As Object, e As TextChangedEventArgs)
        If historyView Is Nothing Then Return
        Dim query = HistorySearchBox.Text.Trim()
        historyView.Filter = If(String.IsNullOrWhiteSpace(query), Nothing,
            Function(item)
                Dim row = TryCast(item, BrowserHistoryItem)
                Return row IsNot Nothing AndAlso (
                    row.Url.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                    row.Title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                    row.Browser.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                    row.Source.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            End Function)
    End Sub

    Private Sub TreeSearch_TextChanged(sender As Object, e As TextChangedEventArgs)
        Dim query = TreeSearchBox.Text.Trim()
        For Each root In FileTree.Items.OfType(Of TreeViewItem)()
            FilterTree(root, query)
        Next
    End Sub

    Private Function FilterTree(item As TreeViewItem, query As String) As Boolean
        Dim selfMatches = String.IsNullOrWhiteSpace(query) OrElse item.Header?.ToString().IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
        Dim childMatches = item.Items.OfType(Of TreeViewItem)().Any(Function(child) FilterTree(child, query))
        item.Visibility = If(selfMatches OrElse childMatches, Visibility.Visible, Visibility.Collapsed)
        Return selfMatches OrElse childMatches
    End Function

    Private Sub HistoryGrid_MouseDoubleClick(sender As Object, e As MouseButtonEventArgs)
        Dim row = TryCast(HistoryGrid.SelectedItem, BrowserHistoryItem)
        If row Is Nothing Then Return
        If Uri.TryCreate(row.Url, UriKind.Absolute, Nothing) Then
            Try
                Process.Start(New ProcessStartInfo(row.Url) With {.UseShellExecute = True})
            Catch ex As Exception
                StatusText.Text = ex.Message
            End Try
        End If
    End Sub

    Private Sub SetBusy(value As Boolean, Optional message As String = "")
        busy = value
        BusyBar.Visibility = If(value, Visibility.Visible, Visibility.Collapsed)
        For Each button In New Button() {OpenImageButton, OpenFolderButton, UseDiskButton, RefreshButton, IndexHistoryButton, ExportButton}
            button.IsEnabled = Not value
        Next
        If Not String.IsNullOrWhiteSpace(message) Then StatusText.Text = message
    End Sub

    Private Shared Function FsName(path As String) As String
        Return path.TrimEnd("\"c, "/"c).Split("\"c, "/"c).LastOrDefault()
    End Function

    Private Shared Function FormatSize(bytes As Long) As String
        Dim units = New String() {"B", "KB", "MB", "GB", "TB", "PB"}
        Dim value = CDbl(Math.Max(0, bytes))
        Dim unit = 0
        While value >= 1024 AndAlso unit < units.Length - 1
            value /= 1024
            unit += 1
        End While
        Return $"{value:N2} {units(unit)}"
    End Function
End Class

Public Enum TriageSourceKind
    None
    Directory
    DiskImage
    PhysicalDisk
End Enum

Public Enum TriageFileSystemBackend
    DiscUtils
    Apfs
End Enum

Public Class TriageNode
    Public Property ContainerPath As String
    Public Property IsDirectory As Boolean
    Public Property VolumeIndex As Integer
    Public Property InternalPath As String
    Public Property SourceKind As TriageSourceKind
    Public Property FileSystemBackend As TriageFileSystemBackend
    Public Property ContainerOffset As Long

    Public Sub New(
        containerPath As String,
        isDirectory As Boolean,
        volumeIndex As Integer,
        internalPath As String,
        sourceKind As TriageSourceKind,
        Optional fileSystemBackend As TriageFileSystemBackend = TriageFileSystemBackend.DiscUtils,
        Optional containerOffset As Long = 0)

        Me.ContainerPath = containerPath
        Me.IsDirectory = isDirectory
        Me.VolumeIndex = volumeIndex
        Me.InternalPath = internalPath
        Me.SourceKind = sourceKind
        Me.FileSystemBackend = fileSystemBackend
        Me.ContainerOffset = containerOffset
    End Sub

    Public ReadOnly Property DisplayName As String
        Get
            Dim name = System.IO.Path.GetFileName(InternalPath.TrimEnd("\"c, "/"c))
            Return If(String.IsNullOrWhiteSpace(name), Path.GetFileName(ContainerPath.TrimEnd("\"c, "/"c)), name)
        End Get
    End Property

    Public ReadOnly Property DisplayPath As String
        Get
            Return If(SourceKind = TriageSourceKind.Directory, InternalPath, $"{ContainerPath} :: {InternalPath}")
        End Get
    End Property
End Class

Public Class BrowserHistoryItem
    Public Property Browser As String
    Public Property VisitedAt As String
    Public Property VisitedAtRaw As DateTime
    Public Property Title As String
    Public Property Url As String
    Public Property Source As String
End Class

Public NotInheritable Class TriageFileSystemHandle
    Implements IDisposable

    Public ReadOnly Property FileSystem As DiscFileSystem
    Private ReadOnly sourceStream As Stream
    Private ReadOnly volumeStream As Stream

    Public Sub New(sourceStream As Stream, fileSystem As DiscFileSystem, Optional volumeStream As Stream = Nothing)
        Me.sourceStream = sourceStream
        Me.FileSystem = fileSystem
        Me.volumeStream = volumeStream
    End Sub

    Public Sub Dispose() Implements IDisposable.Dispose
        FileSystem.Dispose()
        If volumeStream IsNot Nothing AndAlso Not Object.ReferenceEquals(volumeStream, FileSystem) Then volumeStream.Dispose()
        sourceStream.Dispose()
    End Sub
End Class
