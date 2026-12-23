Imports System.IO
Imports System.IO.Compression
Imports System.Text
Imports Npgsql

Partial Public Class ExportadorXML

    ''' <summary>Nomes já gravados em cada ZipArchive aberto (ZipArchive em modo Create não permite listar as entradas).</summary>
    Private NotInheritable Class NomesDoZip
        Public ReadOnly Nomes As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
    End Class

    Private Shared ReadOnly NomesPorZip As New System.Runtime.CompilerServices.ConditionalWeakTable(Of ZipArchive, NomesDoZip)()

    Private Shared Function Base64ParaBytesXml(valor As Object) As Byte()

        If valor Is Nothing OrElse valor Is DBNull.Value Then
            Return Array.Empty(Of Byte)()
        End If

        Dim texto As String = valor.ToString()

        If String.IsNullOrWhiteSpace(texto) Then
            Return Array.Empty(Of Byte)()
        End If

        texto = texto.Trim()

        ' Primeiro tenta tratar como Base64
        Try
            Return Convert.FromBase64String(texto)
        Catch
            ' Se não for Base64, trata como XML puro
            Return Encoding.UTF8.GetBytes(texto)
        End Try

    End Function

    Private Shared Function XmlParaBytes(valor As Object) As Byte()

        If valor Is Nothing OrElse valor Is DBNull.Value Then
            Return Array.Empty(Of Byte)()
        End If

        Return DirectCast(valor, Byte())

    End Function
    Public Shared Function NomeArquivoValido(nome As String) As String
        Dim resultado As String = If(nome, "")
        For Each caractere In Path.GetInvalidFileNameChars()
            resultado = resultado.Replace(caractere, "_"c)
        Next
        Return resultado.Trim()
    End Function

    ''' <summary>
    ''' Abre um ZIP novo para escrita. Se já existir um arquivo nesse caminho, ele é
    ''' APAGADO antes — nunca reaberto em modo Update.
    ''' </summary>
    ''' <remarks>
    ''' O modo Update do <see cref="ZipArchive"/> reescreve o arquivo inteiro ao
    ''' fechar e já fez um teste real em produção perder quase todo o conteúdo
    ''' quando as entradas eram zips aninhados (exportar por série). Todos os
    ''' fluxos já apagavam o destino antes de exportar (tela, agendamento e zips
    ''' temporários por empresa), então recriar aqui só elimina o caso arriscado.
    ''' </remarks>
    Private Shared Function AbrirZip(caminho As String) As ZipArchive
        If File.Exists(caminho) Then
            File.Delete(caminho)
        End If

        Return ZipFile.Open(caminho, ZipArchiveMode.Create)
    End Function

    ''' <summary>
    ''' Escreve um XML (array de bytes) diretamente no ZIP, sem conversão de codificação.
    ''' </summary>
    Private Shared Sub ExportarXml(zip As ZipArchive, nomeArquivo As String, bytesXml As Byte())
        If bytesXml Is Nothing OrElse bytesXml.Length = 0 Then Return

        ' Dois documentos com o mesmo nome (ex.: NF-e de mesmo número em séries
        ' diferentes) virariam duas entradas iguais no ZIP, e ao extrair um
        ' sobrescreveria o outro. Mantém todos, acrescentando _2, _3...
        Dim usados As HashSet(Of String)
        SyncLock NomesPorZip
            usados = NomesPorZip.GetOrCreateValue(zip).Nomes
        End SyncLock
        Dim nomeFinal As String = nomeArquivo
        Dim sufixo As Integer = 1
        Do While Not usados.Add(nomeFinal)
            sufixo += 1
            nomeFinal = Path.GetFileNameWithoutExtension(nomeArquivo) & "_" & sufixo & Path.GetExtension(nomeArquivo)
        Loop

        Dim entry = zip.CreateEntry(nomeFinal)
        Using stream = entry.Open()
            stream.Write(bytesXml, 0, bytesXml.Length)
        End Using
    End Sub

    ''' <summary>
    ''' Usado pela exportação "por série" (<see cref="ExportarNFCe"/>/<see cref="ExportarNFe"/>
    ''' com <c>agruparPorSerie=True</c>): devolve o zip temporário (criando-o se
    ''' for a primeira vez) correspondente à série do documento atual, pra
    ''' escrever nele em vez de escrever direto no zip principal.
    ''' </summary>
    Private Shared Function ObterOuCriarZipSerie(
        zipsPorSerie As Dictionary(Of String, ZipArchive),
        arquivosPorSerie As Dictionary(Of String, String),
        pastaTemporaria As String,
        valorSerie As Object) As ZipArchive

        Dim serieTexto As String = If(valorSerie Is Nothing OrElse valorSerie Is DBNull.Value, "", valorSerie.ToString().Trim())
        Dim chave As String = NomeArquivoValido(If(String.IsNullOrWhiteSpace(serieTexto), "SemSerie", serieTexto))

        If Not zipsPorSerie.ContainsKey(chave) Then
            Dim caminho As String = Path.Combine(pastaTemporaria, $"{chave}.zip")
            arquivosPorSerie(chave) = caminho
            zipsPorSerie(chave) = AbrirZip(caminho)
        End If

        Return zipsPorSerie(chave)
    End Function

    ''' <summary>
    ''' Fecha os zips por série já preenchidos por <see cref="ObterOuCriarZipSerie"/>
    ''' e junta cada um, como um arquivo à parte, dentro do zip principal —
    ''' mesma ideia de <see cref="ExportarTodasEmpresas"/> (que agrupa por
    ''' empresa), só que aninhando por série. <paramref name="prefixo"/> evita
    ''' colisão de nome quando o zip principal recebe tanto NFC-e quanto NFe
    ''' (modelo "Ambos" chama <see cref="ExportarNFCe"/> e <see cref="ExportarNFe"/>
    ''' no mesmo arquivo de destino).
    ''' </summary>
    Private Shared Sub MesclarZipsPorSerie(
        zip As ZipArchive,
        zipsPorSerie As Dictionary(Of String, ZipArchive),
        arquivosPorSerie As Dictionary(Of String, String),
        prefixo As String)

        For Each par In zipsPorSerie
            par.Value.Dispose()
        Next

        For Each par In arquivosPorSerie
            zip.CreateEntryFromFile(par.Value, $"{prefixo}_{par.Key}.zip", CompressionLevel.Optimal)
        Next
    End Sub
End Class
