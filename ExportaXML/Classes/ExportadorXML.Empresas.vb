Imports System.IO
Imports System.IO.Compression
Imports System.Text
Imports Npgsql

''' <summary>Exportação de várias empresas de uma vez (um ZIP por empresa dentro do ZIP final).</summary>
Partial Public Class ExportadorXML

    ''' <summary>
    ''' Gera um ZIP por empresa (usando <see cref="ExportarSaida"/>, que abre
    ''' cada zip de empresa uma única vez) e devolve os caminhos gerados —
    ''' SEM tocar no zip final. Quem chama (<see cref="ExportarTodasEmpresas"/>
    ''' ou o loop multi-banco de <see cref="FrmPrincipal"/>) decide quando
    ''' juntar tudo com <see cref="MesclarZipsDeEmpresas"/>.
    ''' </summary>
    Public Shared Function GerarZipsPorEmpresa(
        conn As NpgsqlConnection,
        empresas As List(Of EmpresaItem),
        dataInicial As Date,
        dataFinal As Date,
        pastaTemporaria As String,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        incluirInutilizados As Boolean,
        modelo As Integer,
        cupomInicial As Integer?,
        cupomFinal As Integer?,
        serie As String,
        Optional atualizarStatus As Action(Of String) = Nothing,
        Optional atualizarProgresso As Action(Of Integer, Integer) = Nothing,
        Optional agruparPorSerie As Boolean = False) As List(Of String)

        Dim empresasValidas = empresas.Where(Function(emp) emp.Codigo <> 0).ToList()
        Dim totalEmpresas As Integer = empresasValidas.Count
        Dim contadorEmpresa As Integer = 0
        Dim totalProcessadoGeral As Integer = 0
        Dim arquivosGerados As New List(Of String)
        Dim totalGeral As Integer = 0

        For Each empresa In empresasValidas
            totalGeral += ContarXMLs(conn, empresa.Codigo, dataInicial, dataFinal, incluirEmitidos, incluirCancelados, incluirInutilizados, modelo, cupomInicial, cupomFinal, serie)
        Next

        For Each empresa In empresasValidas
            contadorEmpresa += 1

            atualizarStatus?.Invoke($"Exportando empresa {contadorEmpresa} de {totalEmpresas}...")
            atualizarStatus?.Invoke($"Empresa: {empresa.Nome}")

            Dim nomeEmpresa As String = NomeArquivoValido(empresa.Nome)

            Dim nomeZipEmpresa As String = $"{empresa.Codigo:000}_{nomeEmpresa}.zip"
            Dim caminhoZipEmpresa As String = Path.Combine(pastaTemporaria, nomeZipEmpresa)

            If File.Exists(caminhoZipEmpresa) Then
                File.Delete(caminhoZipEmpresa)
            End If

            ExportarSaida(conn, empresa.Codigo, dataInicial, dataFinal, caminhoZipEmpresa, incluirEmitidos, incluirCancelados, incluirInutilizados, modelo, cupomInicial, cupomFinal, serie,
                Sub(processados, total)
                    totalProcessadoGeral += 1
                    atualizarProgresso?.Invoke(totalProcessadoGeral, totalGeral)
                End Sub, agruparPorSerie)

            If File.Exists(caminhoZipEmpresa) Then
                arquivosGerados.Add(caminhoZipEmpresa)
            End If
        Next

        Return arquivosGerados
    End Function

    ''' <summary>
    ''' Junta os zips de empresa (de <see cref="GerarZipsPorEmpresa"/>, de um
    ''' ou mais bancos) dentro do zip final. O zip final é SEMPRE criado do zero
    ''' (se já existir no caminho, é apagado), então chame no MÁXIMO uma vez por
    ''' exportação: se tiver vários bancos, acumule TODOS os caminhos de todos
    ''' eles numa lista só e chame este método UMA VEZ no final — uma segunda
    ''' chamada substituiria o resultado da primeira.
    ''' </summary>
    Public Shared Sub MesclarZipsDeEmpresas(caminhoFinal As String, arquivosGerados As List(Of String))
        Using zipFinal As ZipArchive = AbrirZip(caminhoFinal)
            For Each caminhoZipEmpresa In arquivosGerados
                Dim nomeArquivo As String = Path.GetFileName(caminhoZipEmpresa)
                zipFinal.CreateEntryFromFile(caminhoZipEmpresa, nomeArquivo, CompressionLevel.Optimal)
            Next
        End Using
    End Sub

    ''' <summary>
    ''' Exporta os XMLs de saída de várias empresas de uma vez, empacotando tudo
    ''' num único .zip final (um .zip por empresa dentro do .zip geral). Serve
    ''' quando só existe UM banco: gera os zips de empresa e já junta tudo no zip
    ''' final, numa passada só.
    ''' </summary>
    ''' <remarks>
    ''' Passo a passo: 1) conta o total esperado (pra barra de progresso);
    ''' 2) pra cada empresa, exporta NFC-e e/ou NFe (conforme o modelo) num .zip
    ''' temporário próprio, nomeado "{codigo}_{empresa}.zip"; 3) no final, junta
    ''' esses .zips dentro do .zip final como entradas (cópia de arquivo pra
    ''' arquivo, sem descompactar os XMLs); 4) sempre apaga a pasta temporária no
    ''' <c>Finally</c> (se um arquivo estiver em uso, só ignora, pra não
    ''' interromper uma exportação que já deu certo). Empresas com Codigo=0 (o
    ''' item "Todas as empresas") são ignoradas.
    ''' </remarks>
    Public Shared Sub ExportarTodasEmpresas(
        conn As NpgsqlConnection,
        empresas As List(Of EmpresaItem),
        dataInicial As Date,
        dataFinal As Date,
        caminhoFinal As String,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        incluirInutilizados As Boolean,
        modelo As Integer,
        cupomInicial As Integer?,
        cupomFinal As Integer?,
        serie As String,
        Optional atualizarStatus As Action(Of String) = Nothing,
        Optional atualizarProgresso As Action(Of Integer, Integer) = Nothing,
        Optional agruparPorSerie As Boolean = False)

        Dim pastaTemporaria As String = Path.Combine(Path.GetTempPath(), "ExportadorXML_" & Guid.NewGuid().ToString())
        Directory.CreateDirectory(pastaTemporaria)

        Try
            Dim arquivosGerados = GerarZipsPorEmpresa(conn, empresas, dataInicial, dataFinal, pastaTemporaria,
                incluirEmitidos, incluirCancelados, incluirInutilizados, modelo, cupomInicial, cupomFinal, serie,
                atualizarStatus, atualizarProgresso, agruparPorSerie)

            atualizarStatus?.Invoke("Montando ZIP final...")
            MesclarZipsDeEmpresas(caminhoFinal, arquivosGerados)
            atualizarStatus?.Invoke("ZIP finalizado.")
        Finally
            If Directory.Exists(pastaTemporaria) Then
                Try
                    Directory.Delete(pastaTemporaria, True)
                Catch
                    ' Se algum arquivo estiver em uso, não interrompe a exportação.
                End Try
            End If
        End Try
    End Sub

End Class
