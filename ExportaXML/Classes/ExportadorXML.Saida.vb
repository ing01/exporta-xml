Imports System.IO
Imports System.IO.Compression
Imports System.Text
Imports Npgsql

''' <summary>Exportação e pesquisa de documentos de SAÍDA (NFC-e e NFe).</summary>
Partial Public Class ExportadorXML

    ''' <summary>
    ''' Exporta NFC-e. Recebe o <see cref="ZipArchive"/> de destino JÁ ABERTO
    ''' (não um caminho) — quem chama decide quando abrir/fechar, pra permitir
    ''' reaproveitar o MESMO archive entre NFC-e e NFe (modelo "Ambos") sem
    ''' nunca precisar reabrir um zip já escrito em modo Update (ver
    ''' <see cref="ExportarSaida"/>, que é quem deveria ser chamado na maioria
    ''' dos casos — abrir/fechar na mão só se precisar controlar isso de fora).
    ''' </summary>
    Public Shared Sub ExportarNFCe(
        conn As NpgsqlConnection,
        cod_empresa As Integer,
        dataInicial As Date,
        dataFinal As Date,
        zip As ZipArchive,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        incluirInutilizados As Boolean,
        cupomInicial As Integer?,
        cupomFinal As Integer?,
        Optional serie As String = "",
        Optional atualizarProgresso As Action(Of Integer, Integer) = Nothing,
        Optional agruparPorSerie As Boolean = False)

        Dim sql As String =
    "SELECT
        chave_cfe,
        serie_nfce,
        encode(textsend(xml_autorizado), 'base64') AS xml_autorizado,
        encode(textsend(xml_cancelado), 'base64') AS xml_cancelado,
        encode(
            textsend(
                COALESCE(NULLIF(xml_inutilizacao_nfce, ''), xml_gerado)
            ),
            'base64'
        ) AS xml_inutilizado,
        cancelado,
        inutilizada
     FROM cupons
     WHERE dt_impressao >= @inicio
       AND dt_impressao < @fim"

        sql &= FiltroFaixaDocumento("coo")
        sql &= FiltroSerie(serie, "CAST(serie_nfce AS VARCHAR)")
        sql &= FiltroEmpresa(cod_empresa)
        sql &= FiltroStatusNfce(incluirEmitidos, incluirCancelados, incluirInutilizados)

        sql &= " ORDER BY dt_impressao"

        Dim pastaTemporariaSerie As String = Nothing
        Dim zipsPorSerie As New Dictionary(Of String, ZipArchive)
        Dim arquivosPorSerie As New Dictionary(Of String, String)

        Try
            If agruparPorSerie Then
                pastaTemporariaSerie = Path.Combine(Path.GetTempPath(), "ExportadorXML_Serie_" & Guid.NewGuid().ToString())
                Directory.CreateDirectory(pastaTemporariaSerie)
            End If

            Using cmd As New NpgsqlCommand(sql, conn)
                AdicionarParametrosPeriodo(cmd, dataInicial, dataFinal, cod_empresa)
                AdicionarParametrosDocumento(cmd, cupomInicial, cupomFinal, serie)

                Using reader = cmd.ExecuteReader()
                    Dim processados As Integer = 0

                    While reader.Read()
                        processados += 1
                        Dim chave = reader("chave_cfe").ToString()
                        Dim cancelado = reader("cancelado").ToString().Trim().ToUpper()
                        Dim inutilizada = reader("inutilizada").ToString().Trim().ToUpper()

                        Dim zipDestino As ZipArchive = zip
                        If agruparPorSerie Then
                            zipDestino = ObterOuCriarZipSerie(zipsPorSerie, arquivosPorSerie, pastaTemporariaSerie, reader("serie_nfce"))
                        End If

                        If inutilizada = "S" Then
                            Dim bytes As Byte() = Base64ParaBytesXml(reader("xml_inutilizado"))
                            ExportarXml(zipDestino, chave & "_inutilizacao.xml", bytes)
                        ElseIf cancelado = "S" Then
                            Dim bytes As Byte() = Base64ParaBytesXml(reader("xml_cancelado"))
                            ExportarXml(zipDestino, chave & "_cancelado.xml", bytes)
                        Else
                            Dim bytes As Byte() = Base64ParaBytesXml(reader("xml_autorizado"))
                            ExportarXml(zipDestino, chave & ".xml", bytes)
                        End If

                        atualizarProgresso?.Invoke(processados, 0)
                    End While

                    If agruparPorSerie Then
                        MesclarZipsPorSerie(zip, zipsPorSerie, arquivosPorSerie, "NFCe_Serie")
                    End If
                End Using
            End Using
        Finally
            If pastaTemporariaSerie IsNot Nothing AndAlso Directory.Exists(pastaTemporariaSerie) Then
                Try
                    Directory.Delete(pastaTemporariaSerie, True)
                Catch
                    ' Se algum arquivo estiver em uso, não interrompe a exportação.
                End Try
            End If
        End Try
    End Sub

    ''' <summary>
    ''' Exporta NFe. Mesma ideia de <see cref="ExportarNFCe"/>: recebe o
    ''' <see cref="ZipArchive"/> já aberto — ver <see cref="ExportarSaida"/>.
    ''' </summary>
    Public Shared Sub ExportarNFe(
        conn As NpgsqlConnection,
        cod_empresa As Integer,
        dataInicial As Date,
        dataFinal As Date,
        zip As ZipArchive,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        modelo As Integer,
        cupomInicial As Integer?,
        cupomFinal As Integer?,
        Optional serie As String = "",
        Optional atualizarProgresso As Action(Of Integer, Integer) = Nothing,
        Optional agruparPorSerie As Boolean = False)

        Dim sql As String =
    "SELECT
        num_nota,
        textsend(arq_xml) AS arq_xml,
        nfe_protocan,
        cod_empresa,
        COALESCE(serie, '') AS serie
     FROM vendas
     WHERE dt_emissao >= @inicio
       AND dt_emissao < @fim"

        sql &= FiltroFaixaDocumento("num_nota")
        sql &= FiltroSerie(serie, "serie")
        sql &= FiltroEmpresa(cod_empresa)
        sql &= FiltroCancelamento(incluirEmitidos, incluirCancelados)

        sql &= " ORDER BY dt_emissao, num_nota"

        Dim pastaTemporariaSerie As String = Nothing
        Dim zipsPorSerie As New Dictionary(Of String, ZipArchive)
        Dim arquivosPorSerie As New Dictionary(Of String, String)

        Try
            If agruparPorSerie Then
                pastaTemporariaSerie = Path.Combine(Path.GetTempPath(), "ExportadorXML_Serie_" & Guid.NewGuid().ToString())
                Directory.CreateDirectory(pastaTemporariaSerie)
            End If

            Using cmd As New NpgsqlCommand(sql, conn)
                AdicionarParametrosPeriodo(cmd, dataInicial, dataFinal, cod_empresa)
                AdicionarParametrosDocumento(cmd, cupomInicial, cupomFinal, serie)

                Using reader = cmd.ExecuteReader()
                    Dim processados As Integer = 0

                    While reader.Read()
                        processados += 1

                        If reader("arq_xml") Is DBNull.Value Then
                            Continue While
                        End If

                        Dim numero As String = reader("num_nota").ToString()
                        Dim cancelada As Boolean = Not String.IsNullOrWhiteSpace(reader("nfe_protocan").ToString())
                        Dim nomeArquivo As String = If(cancelada, numero & "_cancelada.xml", numero & ".xml")

                        Dim zipDestino As ZipArchive = zip
                        If agruparPorSerie Then
                            zipDestino = ObterOuCriarZipSerie(zipsPorSerie, arquivosPorSerie, pastaTemporariaSerie, reader("serie"))
                        End If

                        Dim bytes As Byte() = XmlParaBytes(reader("arq_xml"))
                        ExportarXml(zipDestino, nomeArquivo, bytes)

                        atualizarProgresso?.Invoke(processados, 0)
                    End While

                    If agruparPorSerie Then
                        MesclarZipsPorSerie(zip, zipsPorSerie, arquivosPorSerie, "NFe_Serie")
                    End If
                End Using
            End Using
        Finally
            If pastaTemporariaSerie IsNot Nothing AndAlso Directory.Exists(pastaTemporariaSerie) Then
                Try
                    Directory.Delete(pastaTemporariaSerie, True)
                Catch
                    ' Se algum arquivo estiver em uso, não interrompe a exportação.
                End Try
            End If
        End Try
    End Sub

    ''' <summary>
    ''' Exporta Saída (NFC-e e/ou NFe, conforme <paramref name="modelo"/>) pra
    ''' UM ÚNICO arquivo <paramref name="caminhoZip"/>, abrindo-o UMA VEZ SÓ e
    ''' reaproveitando o mesmo <see cref="ZipArchive"/> pros dois modelos
    ''' quando "Ambos" (modelo=0).
    ''' </summary>
    ''' <remarks>
    ''' Antes, "Ambos" chamava <see cref="ExportarNFCe"/> (cria o zip) e depois
    ''' <see cref="ExportarNFe"/> (reabre o MESMO caminho em modo Update) —
    ''' reabrir em modo Update é uma operação bem mais frágil no
    ''' <see cref="ZipArchive"/> do .NET (ele reescreve o arquivo inteiro ao
    ''' fechar), e piorou de vez quando as entradas passaram a ser zips
    ''' aninhados (<paramref name="agruparPorSerie"/>): um teste real em
    ''' produção perdeu quase todo o conteúdo do zip final depois desse
    ''' reaproveitamento. Abrir uma única vez elimina esse reaproveitamento —
    ''' use este método em vez de chamar <see cref="ExportarNFCe"/>/
    ''' <see cref="ExportarNFe"/> diretamente sempre que for possível.
    ''' </remarks>
    Public Shared Sub ExportarSaida(
        conn As NpgsqlConnection,
        cod_empresa As Integer,
        dataInicial As Date,
        dataFinal As Date,
        caminhoZip As String,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        incluirInutilizados As Boolean,
        modelo As Integer,
        cupomInicial As Integer?,
        cupomFinal As Integer?,
        serie As String,
        Optional atualizarProgresso As Action(Of Integer, Integer) = Nothing,
        Optional agruparPorSerie As Boolean = False)

        ' Nomes em minúsculas evitados de propósito: VB.NET não diferencia
        ' maiúsculas/minúsculas, então "exportarNFCe" colidiria com o método
        ' ExportarNFCe (erro BC30454, "Expressão não é um método").
        Dim deveExportarNFCe As Boolean = (modelo = 0 Or modelo = 65)
        Dim deveExportarNFe As Boolean = (modelo = 0 Or modelo = 55)

        Using zip = AbrirZip(caminhoZip)
            If deveExportarNFCe Then
                ExportarNFCe(conn, cod_empresa, dataInicial, dataFinal, zip, incluirEmitidos, incluirCancelados, incluirInutilizados, cupomInicial, cupomFinal, serie, atualizarProgresso, agruparPorSerie)
            End If

            If deveExportarNFe Then
                ExportarNFe(conn, cod_empresa, dataInicial, dataFinal, zip, incluirEmitidos, incluirCancelados, modelo, cupomInicial, cupomFinal, serie, atualizarProgresso, agruparPorSerie)
            End If
        End Using
    End Sub

    Public Shared Function ContarXMLs(
        conn As NpgsqlConnection,
        cod_empresa As Integer,
        dataInicial As Date,
        dataFinal As Date,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        incluirInutilizados As Boolean,
        modelo As Integer,
        cupomInicial As Integer?,
        cupomFinal As Integer?,
        serie As String) As Integer

        '================ NFC-e ==================
        If modelo = 65 Then
            Dim sql As String =
                "SELECT COUNT(*)
                 FROM cupons
                 WHERE dt_impressao >= @inicio
                 AND dt_impressao < @fim"

            sql &= FiltroFaixaDocumento("coo")
            sql &= FiltroSerie(serie, "CAST(serie_nfce AS VARCHAR)")
            sql &= FiltroEmpresa(cod_empresa)
            sql &= FiltroStatusNfce(incluirEmitidos, incluirCancelados, incluirInutilizados)

            Using cmd As New NpgsqlCommand(sql, conn)
                AdicionarParametrosPeriodo(cmd, dataInicial, dataFinal, cod_empresa)
                AdicionarParametrosDocumento(cmd, cupomInicial, cupomFinal, serie)

                Return Convert.ToInt32(cmd.ExecuteScalar())
            End Using

            '================ NFe ==================
        ElseIf modelo = 55 Then
            Dim sql As String =
                "SELECT COUNT(*)
                 FROM vendas
                 WHERE dt_emissao >= @inicio
                 AND dt_emissao < @fim
                 AND COALESCE(arq_xml,'') <> ''"

            sql &= FiltroFaixaDocumento("num_nota")
            sql &= FiltroSerie(serie, "serie")
            sql &= FiltroEmpresa(cod_empresa)
            sql &= FiltroCancelamento(incluirEmitidos, incluirCancelados)

            Using cmd As New NpgsqlCommand(sql, conn)
                AdicionarParametrosPeriodo(cmd, dataInicial, dataFinal, cod_empresa)
                AdicionarParametrosDocumento(cmd, cupomInicial, cupomFinal, serie)

                Return Convert.ToInt32(cmd.ExecuteScalar())
            End Using

            '================ Ambos ==================
        Else
            Dim total As Integer = 0

            total += ContarXMLs(conn, cod_empresa, dataInicial, dataFinal, incluirEmitidos, incluirCancelados, incluirInutilizados, 65, cupomInicial, cupomFinal, serie)
            total += ContarXMLs(conn, cod_empresa, dataInicial, dataFinal, incluirEmitidos, incluirCancelados, incluirInutilizados, 55, cupomInicial, cupomFinal, serie)

            Return total
        End If
    End Function

    ''' <summary>
    ''' Consulta (sem exportar nada) os documentos de saída (NFC-e e/ou NFe)
    ''' que batem com os filtros — alimenta a grade da aba "Exportar / Pesquisar"
    ''' quando a Direção é "Saída". O nome do método é histórico; hoje cobre os
    ''' dois modelos, não só cupom fiscal.
    ''' </summary>
    ''' <param name="modelo">65 = só NFC-e, 55 = só NFe, outro valor = os dois juntos (UNION ALL).</param>
    ''' <returns>
    ''' Uma <see cref="DataTable"/> com as colunas Modelo, Documento, Empresa,
    ''' Serie, Chave, Status, Data — nomes que batem com o
    ''' <c>DataPropertyName</c> das colunas do DataGridView da tela principal.
    ''' </returns>
    ''' <remarks>
    ''' No modo "Ambos", as duas metades do UNION ALL precisam ter as mesmas
    ''' colunas com os MESMOS TIPOS — por isso <c>serie_nfce</c> (integer) é
    ''' convertido com <c>CAST(... AS VARCHAR)</c> pra bater com a série de NFe
    ''' (que já é texto). Já existiu um bug de produção aqui (erro do Postgres
    ''' "invalid input syntax for type integer") por causa desse mismatch —
    ''' não remova esse CAST.
    ''' </remarks>
    Public Shared Function BuscarCupons(
        conn As NpgsqlConnection,
        cod_empresa As Integer,
        dataInicial As Date,
        dataFinal As Date,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        incluirInutilizados As Boolean,
        modelo As Integer,
        cupomInicial As Integer?,
        cupomFinal As Integer?,
        serie As String) As DataTable

        Dim sql As String = ""

        '==========================
        ' NFC-e
        '==========================
        If modelo = 65 Then
            sql =
                "SELECT
                    'NFC-e' AS Modelo,
                    coo AS Documento,
                    cod_empresa AS Empresa,
                    serie_nfce AS Serie,
                    chave_cfe AS Chave,
                    CASE
                        WHEN TRIM(COALESCE(inutilizada,''))='S' THEN
                            CASE WHEN COALESCE(NULLIF(xml_inutilizacao_nfce,''), xml_gerado, '')='' THEN 'INUTILIZADA (SEM XML)' ELSE 'INUTILIZADA' END
                        WHEN TRIM(COALESCE(cancelado,''))='S' THEN
                            CASE WHEN COALESCE(xml_cancelado,'')='' THEN 'CANCELADA (SEM XML)' ELSE 'CANCELADA' END
                        ELSE
                            CASE WHEN COALESCE(xml_autorizado,'')='' THEN 'EMITIDA (SEM XML)' ELSE 'EMITIDA' END
                    END AS Status,
                    CASE
                        WHEN TRIM(COALESCE(inutilizada,''))='S' THEN COALESCE(NULLIF(xml_inutilizacao_nfce,''), xml_gerado, '')=''
                        WHEN TRIM(COALESCE(cancelado,''))='S' THEN COALESCE(xml_cancelado,'')=''
                        ELSE COALESCE(xml_autorizado,'')=''
                    END AS SemXml,
                    dt_impressao AS Data
                FROM cupons
                WHERE dt_impressao >= @inicio
                AND dt_impressao < @fim"

            sql &= FiltroFaixaDocumento("coo")
            sql &= FiltroSerie(serie, "CAST(serie_nfce AS VARCHAR)")
            sql &= FiltroEmpresa(cod_empresa)
            sql &= FiltroStatusNfce(incluirEmitidos, incluirCancelados, incluirInutilizados)

            sql &= " ORDER BY Data"

            '==========================
            ' NFe
            '==========================
        ElseIf modelo = 55 Then
            sql =
                "SELECT
                    'NFe' AS Modelo,
                    num_nota AS Documento,
                    cod_empresa AS Empresa,
                    '' AS Serie,
                    CAST(num_nota AS VARCHAR) AS Chave,
                    CASE
                        WHEN COALESCE(nfe_protocan,'')<>'' AND COALESCE(arq_xml,'')='' THEN 'CANCELADA (SEM XML)'
                        WHEN COALESCE(nfe_protocan,'')<>'' THEN 'CANCELADA'
                        WHEN COALESCE(cod_status,0)=15 THEN 'INUTILIZADA'
                        WHEN COALESCE(arq_xml,'')='' THEN 'EMITIDA (SEM XML)'
                        ELSE 'EMITIDA'
                    END AS Status,
                    COALESCE(arq_xml,'')='' AS SemXml,
                    dt_emissao AS Data
                FROM vendas
                WHERE dt_emissao >= @inicio
                AND dt_emissao < @fim"

            sql &= FiltroFaixaDocumento("num_nota")
            sql &= FiltroSerie(serie, "serie")
            sql &= FiltroEmpresa(cod_empresa)
            sql &= FiltroStatusNfe(incluirEmitidos, incluirCancelados, incluirInutilizados)

            sql &= " ORDER BY Data"

            '==========================
            ' AMBOS
            '==========================
        Else
            sql =
                "SELECT *
                FROM (
                    SELECT
                        'NFC-e' AS Modelo,
                        coo AS Documento,
                        cod_empresa AS Empresa,
                        CAST(serie_nfce AS VARCHAR) AS Serie,
                        chave_cfe AS Chave,
                        CASE
                            WHEN TRIM(COALESCE(inutilizada,''))='S' THEN
                                CASE WHEN COALESCE(NULLIF(xml_inutilizacao_nfce,''), xml_gerado, '')='' THEN 'INUTILIZADA (SEM XML)' ELSE 'INUTILIZADA' END
                            WHEN TRIM(COALESCE(cancelado,''))='S' THEN
                                CASE WHEN COALESCE(xml_cancelado,'')='' THEN 'CANCELADA (SEM XML)' ELSE 'CANCELADA' END
                            ELSE
                                CASE WHEN COALESCE(xml_autorizado,'')='' THEN 'EMITIDA (SEM XML)' ELSE 'EMITIDA' END
                        END AS Status,
                        CASE
                            WHEN TRIM(COALESCE(inutilizada,''))='S' THEN COALESCE(NULLIF(xml_inutilizacao_nfce,''), xml_gerado, '')=''
                            WHEN TRIM(COALESCE(cancelado,''))='S' THEN COALESCE(xml_cancelado,'')=''
                            ELSE COALESCE(xml_autorizado,'')=''
                        END AS SemXml,
                        dt_impressao AS Data
                    FROM cupons
                    WHERE dt_impressao >= @inicio
                    AND dt_impressao < @fim"

            sql &= FiltroFaixaDocumento("coo")
            sql &= FiltroSerie(serie, "CAST(serie_nfce AS VARCHAR)")
            sql &= FiltroEmpresa(cod_empresa)
            sql &= FiltroStatusNfce(incluirEmitidos, incluirCancelados, incluirInutilizados)

            sql &=
                "
                UNION ALL

                SELECT
                    'NFe' AS Modelo,
                    num_nota AS Documento,
                    cod_empresa AS Empresa,
                    '' AS Serie,
                    CAST(num_nota AS VARCHAR) AS Chave,
                    CASE
                        WHEN COALESCE(nfe_protocan,'')<>'' AND COALESCE(arq_xml,'')='' THEN 'CANCELADA (SEM XML)'
                        WHEN COALESCE(nfe_protocan,'')<>'' THEN 'CANCELADA'
                        WHEN COALESCE(cod_status,0)=15 THEN 'INUTILIZADA'
                        WHEN COALESCE(arq_xml,'')='' THEN 'EMITIDA (SEM XML)'
                        ELSE 'EMITIDA'
                    END AS Status,
                    COALESCE(arq_xml,'')='' AS SemXml,
                    dt_emissao AS Data
                FROM vendas
                WHERE dt_emissao >= @inicio
                AND dt_emissao < @fim"

            sql &= FiltroFaixaDocumento("num_nota")
            sql &= FiltroSerie(serie, "serie")
            sql &= FiltroEmpresa(cod_empresa)
            sql &= FiltroStatusNfe(incluirEmitidos, incluirCancelados, incluirInutilizados)

            sql &=
                "
                ) consulta
                ORDER BY Data"
        End If

        Dim tabela As New DataTable()

        Using cmd As New NpgsqlCommand(sql, conn)
            AdicionarParametrosPeriodo(cmd, dataInicial, dataFinal, cod_empresa)
            AdicionarParametrosDocumento(cmd, cupomInicial, cupomFinal, serie)

            Using da As New NpgsqlDataAdapter(cmd)
                da.Fill(tabela)
            End Using
        End Using

        Return tabela
    End Function

End Class
