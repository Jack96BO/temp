Imports System.IO
Imports System.Threading.Tasks
Imports System.Windows
Imports System.Windows.Controls
Imports Microsoft.Win32

Public Class DiskBackupControl
    Inherits UserControl

    Private operationInProgress As Boolean

    Public Sub New()
        InitializeComponent()
        AddHandler Loaded, AddressOf DiskBackupControl_Load
        AddHandler Button1.Click, AddressOf Button1_Click
        AddHandler Button2.Click, AddressOf Button2_Click
        AddHandler Button3.Click, AddressOf Button3_Click
        AddHandler PreviewButton.Click, AddressOf PreviewButton_Click
    End Sub

    Private Async Sub DiskBackupControl_Load(sender As Object, e As RoutedEventArgs)
        Await CaricaDischiAsync()
    End Sub

    Private Async Function CaricaDischiAsync() As Task
        If operationInProgress Then Return
        SetOperationInProgress(True)
        ProgressBar1.IsIndeterminate = True
        Try
            Dim disks = Await Task.Run(Function() ForensicDiskAcquisition.EnumeratePhysicalDisks())
            ComboBox1.Items.Clear()
            For Each disk In disks
                ComboBox1.Items.Add(disk)
            Next

            If ComboBox1.Items.Count > 0 Then ComboBox1.SelectedIndex = 0
            Log($"Scansione completata: rilevati {ComboBox1.Items.Count} dischi fisici.")
            If ComboBox1.Items.Count = 0 Then
                MessageBox.Show(
                    "Non è stata rilevata alcuna unità fisica. Verificare i permessi amministrativi e ricaricare la scansione.",
                    "Nessun disco", MessageBoxButton.OK, MessageBoxImage.Warning)
            End If
        Catch ex As Exception
            Log("Errore nella scansione dei dischi: " & ex.Message)
            MessageBox.Show("Errore nella scansione dei dischi: " & ex.Message, "Errore", MessageBoxButton.OK, MessageBoxImage.Error)
        Finally
            ProgressBar1.IsIndeterminate = False
            SetOperationInProgress(False)
        End Try
    End Function

    Private Async Sub Button2_Click(sender As Object, e As RoutedEventArgs)
        Await CaricaDischiAsync()
    End Sub

    Private Sub PreviewButton_Click(sender As Object, e As RoutedEventArgs)
        Dim selectedDisk = TryCast(ComboBox1.SelectedItem, PhysicalDiskInfo)
        If selectedDisk Is Nothing Then
            MessageBox.Show("Seleziona prima un disco fisico.", "Nessun disco selezionato",
                            MessageBoxButton.OK, MessageBoxImage.Warning)
            Return
        End If

        Dim window As New TriageWindow(selectedDisk.DeviceId) With {
            .Owner = System.Windows.Window.GetWindow(Me)
        }
        window.Show()
    End Sub

    Private Sub Button3_Click(sender As Object, e As RoutedEventArgs)
        Dim saveFileDialog As New SaveFileDialog With {
            .Filter = "Immagine disco RAW (*.img)|*.img",
            .DefaultExt = ".img",
            .AddExtension = True,
            .OverwritePrompt = True,
            .Title = "Salva immagine del disco fisico"
        }
        If Not String.IsNullOrWhiteSpace(TextBoxFilePath.Text) Then
            saveFileDialog.InitialDirectory = Path.GetDirectoryName(Path.GetFullPath(TextBoxFilePath.Text))
            saveFileDialog.FileName = Path.GetFileName(TextBoxFilePath.Text)
        End If

        If saveFileDialog.ShowDialog() = True Then
            TextBoxFilePath.Text = saveFileDialog.FileName
        End If
    End Sub

    Private Async Sub Button1_Click(sender As Object, e As RoutedEventArgs)
        If ComboBox1.SelectedItem Is Nothing OrElse String.IsNullOrWhiteSpace(TextBoxFilePath.Text) Then
            MessageBox.Show("Seleziona un disco sorgente e un percorso di destinazione!", "Errore", MessageBoxButton.OK, MessageBoxImage.Warning)
            Return
        End If

        Dim selectedDisk = TryCast(ComboBox1.SelectedItem, PhysicalDiskInfo)
        If selectedDisk Is Nothing Then
            MessageBox.Show("Il disco selezionato non è valido.", "Errore", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End If

        Dim targetFilePath As String
        Try
            targetFilePath = Path.GetFullPath(TextBoxFilePath.Text.Trim())
        Catch ex As Exception
            MessageBox.Show("Percorso di destinazione non valido: " & ex.Message, "Errore",
                            MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End Try

        If Not String.Equals(Path.GetExtension(targetFilePath), ".img", StringComparison.OrdinalIgnoreCase) Then
            targetFilePath = Path.ChangeExtension(targetFilePath, ".img")
            TextBoxFilePath.Text = targetFilePath
        End If

        Dim destinationRoot = Path.GetPathRoot(targetFilePath)
        If Not String.IsNullOrWhiteSpace(destinationRoot) Then
            Try
                Dim destinationDrive As New DriveInfo(destinationRoot)
                If destinationDrive.IsReady AndAlso destinationDrive.AvailableFreeSpace < selectedDisk.SizeBytes Then
                    MessageBox.Show(
                        $"Spazio insufficiente su {destinationRoot}.{Environment.NewLine}" &
                        $"Richiesti: {FormatSize(selectedDisk.SizeBytes)}{Environment.NewLine}" &
                        $"Disponibili: {FormatSize(destinationDrive.AvailableFreeSpace)}",
                        "Destinazione non valida", MessageBoxButton.OK, MessageBoxImage.Error)
                    Return
                End If
            Catch ex As Exception
                MessageBox.Show("Impossibile verificare lo spazio libero sulla destinazione: " & ex.Message,
                                "Destinazione non valida", MessageBoxButton.OK, MessageBoxImage.Error)
                Return
            End Try
        End If

        If File.Exists(targetFilePath) AndAlso
           MessageBox.Show("Il file esiste già. Vuoi sovrascriverlo?",
                           "Conferma sovrascrittura", MessageBoxButton.YesNo,
                           MessageBoxImage.Warning) = MessageBoxResult.No Then
            Return
        End If

        SetOperationInProgress(True)
        ProgressBar1.Value = 0
        ProgressBar1.Maximum = 100
        Log($"Avvio acquisizione forense di {selectedDisk.DeviceId}.")
        Try
            Dim progressHandler As New Progress(Of ForensicAcquisitionProgress)(
                Sub(update)
                    ProgressBar1.Value = update.Percent
                    Log($"Acquisiti {update.AcquiredBytes:N0}/{update.TotalBytes:N0} byte ({update.Percent}%) - settori guasti: {update.BadSectorCount:N0}")
                End Sub)
            Dim result = Await ForensicDiskAcquisition.AcquireAsync(selectedDisk, targetFilePath, progressHandler)
            If result.Succeeded Then
                Log($"Acquisizione verificata: {result.VerifiedBytes:N0} byte riletti dall'immagine.")
                Log($"SHA-256 acquisizione: {result.Sha256}")
                Log($"SHA-256 verifica immagine: {result.VerificationSha256}")
            Else
                Log($"Acquisizione non completata: {result.FailureMessage}")
            End If
            Log($"Report forense: {result.ReportPath}; settori sostituiti con zero: {result.BadSectorCount:N0}")
            MessageBox.Show(
                If(result.Succeeded, "Acquisizione forense completata.", "Acquisizione forense non completata.") &
                $"{Environment.NewLine}{Environment.NewLine}Immagine: {result.ImagePath}{Environment.NewLine}Report: {result.ReportPath}",
                "Esito acquisizione", MessageBoxButton.OK,
                If(result.Succeeded, MessageBoxImage.Information, MessageBoxImage.Error))
        Catch ex As Exception
            Log("Errore durante l'avvio dell'acquisizione: " & ex.Message)
            MessageBox.Show("Errore durante l'acquisizione: " & ex.Message, "Acquisizione non completata",
                            MessageBoxButton.OK, MessageBoxImage.Error)
        Finally
            ProgressBar1.Value = 0
            SetOperationInProgress(False)
        End Try
    End Sub

    Private Sub SetOperationInProgress(value As Boolean)
        operationInProgress = value
        ComboBox1.IsEnabled = Not value
        TextBoxFilePath.IsEnabled = Not value
        Button1.IsEnabled = Not value
        Button2.IsEnabled = Not value
        Button3.IsEnabled = Not value
        PreviewButton.IsEnabled = Not value
    End Sub

    Private Shared Function FormatSize(bytes As Long) As String
        Dim units = {"B", "KB", "MB", "GB", "TB", "PB"}
        Dim value = CDbl(Math.Max(0L, bytes))
        Dim unit = 0
        While value >= 1024 AndAlso unit < units.Length - 1
            value /= 1024
            unit += 1
        End While
        Return $"{value:N2} {units(unit)}"
    End Function

    Private Sub Log(message As String)
        LogBox.Dispatcher.Invoke(Sub()
                                     LogBox.AppendText($"{DateTime.Now:HH:mm:ss} - {message}{Environment.NewLine}")
                                     LogBox.ScrollToEnd()
                                 End Sub)
    End Sub
End Class