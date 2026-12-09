Imports System.Diagnostics
Imports System.Globalization
Imports System.IO
Imports System.Text

Public NotInheritable Class BrowsingHistoryImporter
    Public Shared Async Function ImportFromMountedWindowsAsync(
        mountedRoot As String,
        limit As Integer) As Task(Of List(Of BrowserHistoryItem))
        Dim executable = ResolveExecutable()
        If Not File.Exists(executable) Then
            Throw New FileNotFoundException("BrowsingHistoryView non è stato trovato nella cartella di installazione.", executable)
        End If

        Dim profileSource = ResolveProfileSource(mountedRoot)
        If profileSource Is Nothing Then
            Throw New DirectoryNotFoundException(
                $"Non è stata trovata una cartella profili Windows sotto '{mountedRoot}'.")
        End If

        Dim outputPath = Path.Combine(Path.GetTempPath(), $"browsing-history-{Guid.NewGuid():N}.csv")
        Dim arguments = New StringBuilder()
        arguments.Append("/HistorySource ").Append(profileSource.SourceType).Append(" ")
        arguments.Append(Quote(profileSource.Folder, "/HistorySourceFolder")).Append(" ")
        arguments.Append("/VisitTimeFilterType 1 /LoadIE 1 /LoadFirefox 1 /LoadChrome 1 /LoadSafari 1 ")
        arguments.Append("/SaveDirect ").Append(Quote(outputPath, "/scomma"))

        Try
            Dim startInfo As New ProcessStartInfo With {
                .FileName = executable,
                .Arguments = arguments.ToString(),
                .UseShellExecute = False,
                .CreateNoWindow = True,
                .WorkingDirectory = Path.GetDirectoryName(executable),
                .RedirectStandardOutput = True,
                .RedirectStandardError = True
            }
            Using process As New Process With {.StartInfo = startInfo}
                If Not process.Start() Then
                    Throw New InvalidOperationException("BrowsingHistoryView non è stato avviato.")
                End If
                Dim standardErrorTask = process.StandardError.ReadToEndAsync()
                Dim standardOutputTask = process.StandardOutput.ReadToEndAsync()
                Await process.WaitForExitAsync()
                Dim standardError = Await standardErrorTask
                Dim standardOutput = Await standardOutputTask
                If Not File.Exists(outputPath) OrElse New FileInfo(outputPath).Length = 0 Then
                    Dim detail = If(String.IsNullOrWhiteSpace(standardError), standardOutput, standardError)
                    Throw New InvalidDataException(
                        $"BrowsingHistoryView ha restituito codice {process.ExitCode} senza produrre risultati. {detail}".Trim())
                End If
            End Using

            Return ParseCsv(outputPath, limit)
        Finally
            If File.Exists(outputPath) Then File.Delete(outputPath)
        End Try
    End Function

    Private Shared Function ResolveExecutable() As String
        Return Path.Combine(AppContext.BaseDirectory, "Tools", "BrowsingHistoryView", "BrowsingHistoryView.exe")
    End Function

    Private Shared Function ResolveProfileSource(mountedRoot As String) As BrowserProfileSource
        If Not Directory.Exists(mountedRoot) Then Return Nothing
        Dim normalized = Path.GetFullPath(mountedRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        Dim name = Path.GetFileName(normalized)
        Dim users = Path.Combine(normalized, "Users")
        Dim documentsAndSettings = Path.Combine(normalized, "Documents and Settings")
        If Directory.Exists(users) Then Return New BrowserProfileSource(users, 3)
        If Directory.Exists(documentsAndSettings) Then Return New BrowserProfileSource(documentsAndSettings, 3)
        If String.Equals(name, "Users", StringComparison.OrdinalIgnoreCase) OrElse
           String.Equals(name, "Documents and Settings", StringComparison.OrdinalIgnoreCase) Then
            Return New BrowserProfileSource(normalized, 3)
        End If

        If LooksLikeUserProfile(normalized) Then Return New BrowserProfileSource(normalized, 4)
        Return Nothing
    End Function

    Private Shared Function LooksLikeUserProfile(profilePath As String) As Boolean
        Return Directory.Exists(Path.Combine(profilePath, "AppData")) OrElse
               File.Exists(Path.Combine(profilePath, "NTUSER.DAT")) OrElse
               File.Exists(Path.Combine(profilePath, "ntuser.dat"))
    End Function

    Private Shared Function Quote(value As String, optionName As String) As String
        Return $"{optionName} ""{value.Replace("""", """""")}"""
    End Function

    Private Shared Function ParseCsv(path As String, limit As Integer) As List(Of BrowserHistoryItem)
        Dim results As New List(Of BrowserHistoryItem)
        Using stream As New FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
            Using reader As New StreamReader(stream, New UTF8Encoding(False), True)
                Dim headerLine = reader.ReadLine()
                If String.IsNullOrWhiteSpace(headerLine) Then Throw New InvalidDataException("Il CSV della cronologia non contiene intestazioni.")
                Dim headers = ParseCsvLine(headerLine)
                Dim urlIndex = FindColumn(headers, "URL")
                Dim titleIndex = FindColumn(headers, "Title")
                Dim visitedIndex = FindColumn(headers, "Visit Time", "Last Visit Time")
                Dim browserIndex = FindColumn(headers, "Web Browser", "Browser")
                Dim profileIndex = FindColumn(headers, "Browser Profile", "User Profile", "Profile")
                Dim historyFileIndex = FindColumn(headers, "History File")

                If urlIndex < 0 Then Throw New InvalidDataException("Il CSV della cronologia non contiene la colonna URL.")
                While Not reader.EndOfStream AndAlso results.Count < limit
                    Dim line = reader.ReadLine()
                    If String.IsNullOrWhiteSpace(line) Then Continue While
                    Dim fields = ParseCsvLine(line)
                    Dim url = Field(fields, urlIndex)
                    If String.IsNullOrWhiteSpace(url) Then Continue While
                    Dim visited As DateTime? = ParseDate(Field(fields, visitedIndex))
                    Dim browser = Field(fields, browserIndex)
                    Dim profile = Field(fields, profileIndex)
                    Dim historyFile = Field(fields, historyFileIndex)
                    results.Add(New BrowserHistoryItem With {
                        .Browser = If(String.IsNullOrWhiteSpace(browser), "Sconosciuto", browser),
                        .Title = Field(fields, titleIndex),
                        .Url = url,
                        .Source = If(String.IsNullOrWhiteSpace(historyFile), profile, historyFile),
                        .VisitedAtRaw = If(visited.HasValue, visited.Value, DateTime.MinValue),
                        .VisitedAt = If(visited.HasValue, visited.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), "")
                    })
                End While
            End Using
        End Using
        Return results.OrderByDescending(Function(item) item.VisitedAtRaw).ToList()
    End Function

    Private Shared Function ParseCsvLine(line As String) As List(Of String)
        Dim fields As New List(Of String)
        Dim field As New StringBuilder
        Dim quoted = False
        For index = 0 To line.Length - 1
            Dim character = line(index)
            If character = """"c Then
                If quoted AndAlso index + 1 < line.Length AndAlso line(index + 1) = """"c Then
                    field.Append(""""c)
                    index += 1
                Else
                    quoted = Not quoted
                End If
            ElseIf character = ","c AndAlso Not quoted Then
                fields.Add(field.ToString())
                field.Clear()
            Else
                field.Append(character)
            End If
        Next
        fields.Add(field.ToString())
        Return fields
    End Function

    Private Shared Function FindColumn(headers As IList(Of String), ParamArray names() As String) As Integer
        For index = 0 To headers.Count - 1
            For Each name In names
                If String.Equals(headers(index).Trim().TrimStart(ChrW(&HFEFF)), name, StringComparison.OrdinalIgnoreCase) Then
                    Return index
                End If
            Next
        Next
        Return -1
    End Function

    Private Shared Function Field(fields As IList(Of String), index As Integer) As String
        Return If(index >= 0 AndAlso index < fields.Count, fields(index), "")
    End Function

    Private Shared Function ParseDate(value As String) As DateTime?
        Dim parsed As DateTime
        If DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, parsed) OrElse
           DateTime.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, parsed) Then
            Return parsed
        End If
        Return Nothing
    End Function
End Class

Public NotInheritable Class BrowserProfileSource
    Public ReadOnly Property Folder As String
    Public ReadOnly Property SourceType As Integer

    Public Sub New(folder As String, sourceType As Integer)
        Me.Folder = folder
        Me.SourceType = sourceType
    End Sub
End Class
