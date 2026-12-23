Imports System.IO
Imports System.IO.Compression
Imports System.Text
Imports Npgsql

''' <summary>Exportação e pesquisa de notas de ENTRADA (compras próprias, devoluções e compras de fornecedores).</summary>
Partial Public Class ExportadorXML

    ''' <summary>
    ''' Exporta os XMLs de "compras próprias" — notas de entrada emitidas pelo
    ''' próprio sistema (<c>compra.nf_propria = 'S'</c>). Recebe o
    ''' <see cref="ZipArchive"/> de destino JÁ ABERTO — ver
    ''' <see cref="ExportarEntrada"/>, que decide quando abrir/fechar (evita
    ''' reabrir o mesmo zip em modo Update entre os três tipos de Entrada).
    ''' </summary>
    ''' <remarks>
    ''' Mesmo padrão de <see cref="ExportarNFCe"/>: escolhe entre
    ''' <c>arq_xml</c> (normal) e <c>arq_xml_cancelado</c> conforme
    ''' <c>nfe_protocan</c> estar preenchido ou não.
    ''' </remarks>
    Public Shared Sub ExportarComprasProprias(
        conn As NpgsqlConnection,
        cod_empresa As Integer,
        cod_fornecedor As Integer,
        dataInicial As Date,
        dataFinal As Date,
        zip As ZipArchive,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        Optional atualizarProgresso As Action(Of Integer, Integer) = Nothing)

        Dim sql As String =
    "SELECT
        chave_nfe,
        textsend(arq_xml) AS arq_xml,
        textsend(arq_xml_cancelado) AS arq_xml_cancelado,
        nfe_protocan
     FROM compra
     WHERE nf_propria = 'S'
       AND dt_emissao >= @inicio
       AND dt_emissao < @fim"

        sql &= FiltroEmpresa(cod_empresa)
        sql &= FiltroFornecedor(cod_fornecedor)
        sql &= FiltroCancelamento(incluirEmitidos, incluirCancelados)

        sql &= " ORDER BY dt_emissao"

        Using cmd As New NpgsqlCommand(sql, conn)
            AdicionarParametrosEntrada(cmd, dataInicial, dataFinal, cod_empresa, cod_fornecedor)

            Using reader = cmd.ExecuteReader()
                Dim processados As Integer = 0

                While reader.Read()
                    processados += 1

                    Dim chave As String = reader("chave_nfe").ToString()
                    If String.IsNullOrWhiteSpace(chave) Then Continue While

                    Dim cancelada As Boolean = Not String.IsNullOrWhiteSpace(reader("nfe_protocan").ToString())

                    If cancelada Then
                        Dim bytes As Byte() = XmlParaBytes(reader("arq_xml_cancelado"))
                        ExportarXml(zip, chave & "_cancelada.xml", bytes)
                    Else
                        Dim bytes As Byte() = XmlParaBytes(reader("arq_xml"))
                        ExportarXml(zip, chave & ".xml", bytes)
                    End If

                    atualizarProgresso?.Invoke(processados, 0)
                End While
            End Using
        End Using
    End Sub

    ''' <summary>
    ''' Exporta os XMLs de "compras de fornecedores" — compras normais de
    ''' fornecedor externo (<c>compra.nf_propria &lt;&gt; 'S'</c>).
    ''' </summary>
    ''' <remarks>
    ''' SÓ FUNCIONA a partir do DS Estoque 4.8.239: antes dessa versão, o DS
    ''' Estoque não gravava o XML de compra de fornecedor em <c>arq_xml</c> —
    ''' só um caminho de arquivo local (do computador de quem importou a
    ''' nota), sem confiabilidade pra exportar. Notas lançadas ANTES da
    ''' atualização continuam sem XML salvo mesmo depois do cliente atualizar
    ''' (a coluna não é preenchida retroativamente) — aparecem na grade
    ''' destacadas como "SEM XML" (ver <see cref="BuscarCompras"/>), do mesmo
    ''' jeito que cupons sem XML gerado.
    ''' </remarks>
    Public Shared Sub ExportarComprasFornecedores(
        conn As NpgsqlConnection,
        cod_empresa As Integer,
        cod_fornecedor As Integer,
        dataInicial As Date,
        dataFinal As Date,
        zip As ZipArchive,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        Optional atualizarProgresso As Action(Of Integer, Integer) = Nothing)

        Dim sql As String =
    "SELECT
        chave_nfe,
        textsend(arq_xml) AS arq_xml,
        textsend(arq_xml_cancelado) AS arq_xml_cancelado,
        nfe_protocan
     FROM compra
     WHERE COALESCE(nf_propria,'') <> 'S'
       AND COALESCE(arq_xml,'') <> ''
       AND dt_emissao >= @inicio
       AND dt_emissao < @fim"

        sql &= FiltroEmpresa(cod_empresa)
        sql &= FiltroFornecedor(cod_fornecedor)
        sql &= FiltroCancelamento(incluirEmitidos, incluirCancelados)

        sql &= " ORDER BY dt_emissao"

        Using cmd As New NpgsqlCommand(sql, conn)
            AdicionarParametrosEntrada(cmd, dataInicial, dataFinal, cod_empresa, cod_fornecedor)

            Using reader = cmd.ExecuteReader()
                Dim processados As Integer = 0

                While reader.Read()
                    processados += 1

                    Dim chave As String = reader("chave_nfe").ToString()
                    If String.IsNullOrWhiteSpace(chave) Then Continue While

                    Dim cancelada As Boolean = Not String.IsNullOrWhiteSpace(reader("nfe_protocan").ToString())

                    If cancelada Then
                        Dim bytes As Byte() = XmlParaBytes(reader("arq_xml_cancelado"))
                        ExportarXml(zip, chave & "_cancelada.xml", bytes)
                    Else
                        Dim bytes As Byte() = XmlParaBytes(reader("arq_xml"))
                        ExportarXml(zip, chave & ".xml", bytes)
                    End If

                    atualizarProgresso?.Invoke(processados, 0)
                End While
            End Using
        End Using
    End Sub

    ''' <summary>
    ''' Exporta os XMLs de devolução de venda (<c>devolucao_venda</c>) — o
    ''' cliente devolveu um produto vendido e isso gerou uma nota fiscal, que
    ''' conta como entrada. Não tem fornecedor (tem <c>cod_cliente</c>, sem
    ''' filtro de combo próprio ainda), então <paramref name="cod_empresa"/> é
    ''' o único filtro além do período.
    ''' </summary>
    Public Shared Sub ExportarDevolucoesVenda(
        conn As NpgsqlConnection,
        cod_empresa As Integer,
        dataInicial As Date,
        dataFinal As Date,
        zip As ZipArchive,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        Optional atualizarProgresso As Action(Of Integer, Integer) = Nothing)

        Dim sql As String =
    "SELECT
        chave_nfe,
        textsend(arq_xml) AS arq_xml,
        textsend(arq_xml_cancelado) AS arq_xml_cancelado,
        nfe_protocan
     FROM devolucao_venda
     WHERE dt_emissao >= @inicio
       AND dt_emissao < @fim"

        sql &= FiltroEmpresa(cod_empresa)
        sql &= FiltroCancelamento(incluirEmitidos, incluirCancelados)

        sql &= " ORDER BY dt_emissao"

        Using cmd As New NpgsqlCommand(sql, conn)
            AdicionarParametrosPeriodo(cmd, dataInicial, dataFinal, cod_empresa)

            Using reader = cmd.ExecuteReader()
                Dim processados As Integer = 0

                While reader.Read()
                    processados += 1

                    Dim chave As String = reader("chave_nfe").ToString()
                    If String.IsNullOrWhiteSpace(chave) Then Continue While

                    Dim cancelada As Boolean = Not String.IsNullOrWhiteSpace(reader("nfe_protocan").ToString())

                    If cancelada Then
                        Dim bytes As Byte() = XmlParaBytes(reader("arq_xml_cancelado"))
                        ExportarXml(zip, chave & "_cancelada.xml", bytes)
                    Else
                        Dim bytes As Byte() = XmlParaBytes(reader("arq_xml"))
                        ExportarXml(zip, chave & ".xml", bytes)
                    End If

                    atualizarProgresso?.Invoke(processados, 0)
                End While
            End Using
        End Using
    End Sub

    ''' <summary>
    ''' Exporta Entrada (Compras Próprias / Devoluções de Venda / Compras de
    ''' Fornecedores, conforme <paramref name="tipoEntrada"/>) pra UM ÚNICO
    ''' arquivo, abrindo-o UMA VEZ SÓ — mesma ideia de <see cref="ExportarSaida"/>
    ''' (ver o remarks lá sobre por que reabrir em modo Update é arriscado,
    ''' ainda mais agora com três tipos em vez de dois).
    ''' </summary>
    ''' <param name="tipoEntrada">
    ''' 1 = Compras Próprias, 2 = Devoluções de Venda, 3 = Compras de
    ''' Fornecedores, 0 = Ambas (Próprias + Devoluções, sentido histórico),
    ''' 4 = Todos (as três). Qualquer outro valor cai em "Todos" por segurança.
    ''' </param>
    Public Shared Sub ExportarEntrada(
        conn As NpgsqlConnection,
        cod_empresa As Integer,
        cod_fornecedor As Integer,
        dataInicial As Date,
        dataFinal As Date,
        caminhoZip As String,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        tipoEntrada As Integer,
        Optional atualizarProgresso As Action(Of Integer, Integer) = Nothing)

        Dim exportarProprias As Boolean
        Dim exportarDevolucoes As Boolean
        Dim exportarFornecedores As Boolean

        Select Case tipoEntrada
            Case 1
                exportarProprias = True : exportarDevolucoes = False : exportarFornecedores = False
            Case 2
                exportarProprias = False : exportarDevolucoes = True : exportarFornecedores = False
            Case 3
                exportarProprias = False : exportarDevolucoes = False : exportarFornecedores = True
            Case 0
                exportarProprias = True : exportarDevolucoes = True : exportarFornecedores = False
            Case Else ' 4 = "Todos", e qualquer valor não previsto cai aqui por segurança (exporta tudo em vez de nada)
                exportarProprias = True : exportarDevolucoes = True : exportarFornecedores = True
        End Select

        Using zip = AbrirZip(caminhoZip)
            If exportarProprias Then
                ExportarComprasProprias(conn, cod_empresa, cod_fornecedor, dataInicial, dataFinal, zip, incluirEmitidos, incluirCancelados, atualizarProgresso)
            End If

            If exportarDevolucoes Then
                ExportarDevolucoesVenda(conn, cod_empresa, dataInicial, dataFinal, zip, incluirEmitidos, incluirCancelados, atualizarProgresso)
            End If

            If exportarFornecedores Then
                ExportarComprasFornecedores(conn, cod_empresa, cod_fornecedor, dataInicial, dataFinal, zip, incluirEmitidos, incluirCancelados, atualizarProgresso)
            End If
        End Using
    End Sub

    ''' <summary>
    ''' Igual a <see cref="ContarXMLs"/>, mas para as fontes de Entrada — usado
    ''' pela barra de progresso de <see cref="ExportarEntrada"/>.
    ''' </summary>
    ''' <param name="tipoEntrada">
    ''' 1 = Compras Próprias, 2 = Devoluções de Venda, 3 = Compras de
    ''' Fornecedores, 0 = Ambas (Próprias + Devoluções), 4 = Todos (as três).
    ''' Qualquer outro valor cai em "Todos" por segurança.
    ''' </param>
    Public Shared Function ContarXMLsEntrada(
        conn As NpgsqlConnection,
        cod_empresa As Integer,
        cod_fornecedor As Integer,
        dataInicial As Date,
        dataFinal As Date,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        tipoEntrada As Integer) As Integer

        Select Case tipoEntrada
            '================ Compras Próprias ==================
            Case 1
                Return ContarEntrada(conn, "compra", "nf_propria = 'S'",
                                     cod_empresa, cod_fornecedor, dataInicial, dataFinal, incluirEmitidos, incluirCancelados)

            '================ Devoluções de Venda ==================
            ' Devolução tem cliente, não fornecedor: o filtro de fornecedor não se aplica.
            Case 2
                Return ContarEntrada(conn, "devolucao_venda", "TRUE",
                                     cod_empresa, 0, dataInicial, dataFinal, incluirEmitidos, incluirCancelados)

            '================ Compras de Fornecedores ==================
            ' Só conta quem já tem arq_xml preenchido (notas do DS Estoque
            ' 4.8.239+) — o que não tiver aparece na grade "SEM XML", mas não
            ' entra nessa contagem (não vai ser exportado de qualquer jeito).
            Case 3
                Return ContarEntrada(conn, "compra", "COALESCE(nf_propria,'') <> 'S' AND COALESCE(arq_xml,'') <> ''",
                                     cod_empresa, cod_fornecedor, dataInicial, dataFinal, incluirEmitidos, incluirCancelados)

            '================ Ambas (Próprias + Devoluções) ==================
            Case 0
                Return ContarXMLsEntrada(conn, cod_empresa, cod_fornecedor, dataInicial, dataFinal, incluirEmitidos, incluirCancelados, 1) +
                       ContarXMLsEntrada(conn, cod_empresa, cod_fornecedor, dataInicial, dataFinal, incluirEmitidos, incluirCancelados, 2)

            '================ Todos (as três) ==================
            Case Else
                Return ContarXMLsEntrada(conn, cod_empresa, cod_fornecedor, dataInicial, dataFinal, incluirEmitidos, incluirCancelados, 1) +
                       ContarXMLsEntrada(conn, cod_empresa, cod_fornecedor, dataInicial, dataFinal, incluirEmitidos, incluirCancelados, 2) +
                       ContarXMLsEntrada(conn, cod_empresa, cod_fornecedor, dataInicial, dataFinal, incluirEmitidos, incluirCancelados, 3)
        End Select
    End Function

    ''' <summary>
    ''' Contagem de uma fonte de Entrada. <paramref name="tabela"/> e
    ''' <paramref name="condicaoBase"/> são sempre constantes internas (nunca
    ''' texto digitado pelo usuário), por isso podem ir direto no SQL.
    ''' </summary>
    Private Shared Function ContarEntrada(
        conn As NpgsqlConnection,
        tabela As String,
        condicaoBase As String,
        cod_empresa As Integer,
        cod_fornecedor As Integer,
        dataInicial As Date,
        dataFinal As Date,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean) As Integer

        Dim sql As String =
            $"SELECT COUNT(*)
              FROM {tabela}
              WHERE {condicaoBase}
              AND dt_emissao >= @inicio
              AND dt_emissao < @fim"

        sql &= FiltroEmpresa(cod_empresa)
        sql &= FiltroFornecedor(cod_fornecedor)
        sql &= FiltroCancelamento(incluirEmitidos, incluirCancelados)

        Using cmd As New NpgsqlCommand(sql, conn)
            AdicionarParametrosEntrada(cmd, dataInicial, dataFinal, cod_empresa, cod_fornecedor)

            Return Convert.ToInt32(cmd.ExecuteScalar())
        End Using
    End Function

    ''' <summary>
    ''' Consulta notas de entrada que batem com os filtros — alimenta a
    ''' grade da aba "Exportar / Pesquisar" quando a Direção é "Entrada".
    ''' </summary>
    ''' <param name="conn">Conexão já aberta.</param>
    ''' <param name="cod_empresa">Código da empresa, ou 0 para todas.</param>
    ''' <param name="cod_fornecedor">
    ''' Código do fornecedor, ou 0 para todos. Só filtra "Compras Próprias" —
    ''' devolução de venda não tem fornecedor (tem cliente), então esse filtro
    ''' é ignorado pras linhas de devolução, que aparecem sempre.
    ''' </param>
    ''' <param name="dataInicial">Primeiro dia do período (por <c>dt_emissao</c>).</param>
    ''' <param name="dataFinal">Último dia do período (inclusive).</param>
    ''' <param name="incluirEmitidos">Inclui notas não canceladas.</param>
    ''' <param name="incluirCancelados">Inclui notas canceladas (<c>nfe_protocan</c> preenchido).</param>
    ''' <param name="tipoEntrada">
    ''' 1 = Compras Próprias, 2 = Devoluções de Venda, 3 = Compras de
    ''' Fornecedores, 0 = Ambas (Próprias + Devoluções), 4 = Todos (as três).
    ''' Qualquer outro valor cai em "Todos" por segurança.
    ''' </param>
    ''' <returns>
    ''' <see cref="DataTable"/> com as mesmas colunas de <see cref="BuscarCupons"/>
    ''' (incluindo "SemXml") mais "Fornecedor" — a coluna "Modelo" identifica a
    ''' origem de cada linha ("Compra Própria", "Devolução" ou "Compra Fornecedor").
    ''' </returns>
    ''' <remarks>
    ''' Compras de fornecedor externo (<c>nf_propria &lt;&gt; 'S'</c>) só têm
    ''' XML salvo em <c>arq_xml</c> a partir do DS Estoque 4.8.239 — notas
    ''' lançadas antes disso aparecem aqui (batem com o filtro de data/status)
    ''' mas com "SemXml"=True, destacadas na grade como as demais (ver
    ''' <see cref="ExportarComprasFornecedores"/>).
    ''' </remarks>
    Public Shared Function BuscarCompras(
        conn As NpgsqlConnection,
        cod_empresa As Integer,
        cod_fornecedor As Integer,
        dataInicial As Date,
        dataFinal As Date,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        tipoEntrada As Integer) As DataTable

        Dim sqlComprasPropias As String =
            "SELECT
                'Compra Própria' AS Modelo,
                c.num_nota AS Documento,
                c.cod_empresa AS Empresa,
                COALESCE(f.nome, '') AS Fornecedor,
                COALESCE(c.serie, '') AS Serie,
                COALESCE(c.chave_nfe, '') AS Chave,
                CASE
                    WHEN COALESCE(c.nfe_protocan, '') <> '' THEN 'CANCELADA'
                    ELSE 'EMITIDA'
                END AS Status,
                FALSE AS SemXml,
                c.dt_emissao AS Data
             FROM compra c
             LEFT JOIN fornecedores f ON f.codigo = c.cod_fornecedor
             WHERE c.nf_propria = 'S'
               AND c.dt_emissao >= @inicio
               AND c.dt_emissao < @fim"

        sqlComprasPropias &= FiltroEmpresa(cod_empresa, "c.cod_empresa")
        sqlComprasPropias &= FiltroFornecedor(cod_fornecedor, "c.cod_fornecedor")
        sqlComprasPropias &= FiltroCancelamento(incluirEmitidos, incluirCancelados, "c.nfe_protocan")

        Dim sqlDevolucoes As String =
            "SELECT
                'Devolução' AS Modelo,
                d.num_nota AS Documento,
                d.cod_empresa AS Empresa,
                ''::character varying AS Fornecedor,
                ''::character varying AS Serie,
                COALESCE(d.chave_nfe, '') AS Chave,
                CASE
                    WHEN COALESCE(d.nfe_protocan, '') <> '' THEN 'CANCELADA'
                    ELSE 'EMITIDA'
                END AS Status,
                FALSE AS SemXml,
                d.dt_emissao AS Data
             FROM devolucao_venda d
             WHERE d.dt_emissao >= @inicio
               AND d.dt_emissao < @fim"

        sqlDevolucoes &= FiltroEmpresa(cod_empresa, "d.cod_empresa")
        sqlDevolucoes &= FiltroCancelamento(incluirEmitidos, incluirCancelados, "d.nfe_protocan")

        Dim sqlComprasFornecedores As String =
            "SELECT
                'Compra Fornecedor' AS Modelo,
                c.num_nota AS Documento,
                c.cod_empresa AS Empresa,
                COALESCE(f.nome, '') AS Fornecedor,
                COALESCE(c.serie, '') AS Serie,
                COALESCE(c.chave_nfe, '') AS Chave,
                CASE
                    WHEN COALESCE(c.nfe_protocan, '') <> '' AND COALESCE(c.arq_xml,'') = '' THEN 'CANCELADA (SEM XML)'
                    WHEN COALESCE(c.nfe_protocan, '') <> '' THEN 'CANCELADA'
                    WHEN COALESCE(c.arq_xml,'') = '' THEN 'EMITIDA (SEM XML)'
                    ELSE 'EMITIDA'
                END AS Status,
                COALESCE(c.arq_xml,'') = '' AS SemXml,
                c.dt_emissao AS Data
             FROM compra c
             LEFT JOIN fornecedores f ON f.codigo = c.cod_fornecedor
             WHERE COALESCE(c.nf_propria,'') <> 'S'
               AND c.dt_emissao >= @inicio
               AND c.dt_emissao < @fim"

        sqlComprasFornecedores &= FiltroEmpresa(cod_empresa, "c.cod_empresa")
        sqlComprasFornecedores &= FiltroFornecedor(cod_fornecedor, "c.cod_fornecedor")
        sqlComprasFornecedores &= FiltroCancelamento(incluirEmitidos, incluirCancelados, "c.nfe_protocan")

        Dim sql As String

        Select Case tipoEntrada
            Case 1
                sql = sqlComprasPropias & " ORDER BY c.dt_emissao"
            Case 2
                sql = sqlDevolucoes & " ORDER BY d.dt_emissao"
            Case 3
                sql = sqlComprasFornecedores & " ORDER BY c.dt_emissao"
            Case 0
                sql = "SELECT * FROM (" & sqlComprasPropias & " UNION ALL " & sqlDevolucoes & ") consulta ORDER BY Data"
            Case Else ' 4 = "Todos", e qualquer valor não previsto
                sql = "SELECT * FROM (" & sqlComprasPropias & " UNION ALL " & sqlDevolucoes & " UNION ALL " & sqlComprasFornecedores & ") consulta ORDER BY Data"
        End Select

        Dim tabela As New DataTable()

        Using cmd As New NpgsqlCommand(sql, conn)
            AdicionarParametrosEntrada(cmd, dataInicial, dataFinal, cod_empresa, cod_fornecedor)

            Using da As New NpgsqlDataAdapter(cmd)
                da.Fill(tabela)
            End Using
        End Using

        Return tabela
    End Function

    ''' <summary>
    ''' Gera um ZIP por empresa de Entrada (usando <see cref="ExportarEntrada"/>,
    ''' que abre cada zip de empresa uma única vez) e devolve os caminhos
    ''' gerados — SEM tocar no zip final. Mesma ideia de
    ''' <see cref="GerarZipsPorEmpresa"/> (Saída): quem chama (<see cref="ExportarTodasEmpresasEntrada"/>
    ''' ou o loop multi-banco de <see cref="FrmPrincipal"/>) decide quando
    ''' juntar tudo com <see cref="MesclarZipsDeEmpresas"/>.
    ''' </summary>
    ''' <param name="tipoEntrada">
    ''' 1 = Compras Próprias, 2 = Devoluções de Venda, 3 = Compras de
    ''' Fornecedores, 0 = Ambas (Próprias + Devoluções), 4 = Todos (as três).
    ''' </param>
    Public Shared Function GerarZipsPorEmpresaEntrada(
        conn As NpgsqlConnection,
        empresas As List(Of EmpresaItem),
        cod_fornecedor As Integer,
        dataInicial As Date,
        dataFinal As Date,
        pastaTemporaria As String,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        tipoEntrada As Integer,
        Optional atualizarStatus As Action(Of String) = Nothing,
        Optional atualizarProgresso As Action(Of Integer, Integer) = Nothing) As List(Of String)

        Dim empresasValidas = empresas.Where(Function(emp) emp.Codigo <> 0).ToList()
        Dim totalEmpresas As Integer = empresasValidas.Count
        Dim contadorEmpresa As Integer = 0
        Dim totalProcessadoGeral As Integer = 0
        Dim arquivosGerados As New List(Of String)
        Dim totalGeral As Integer = 0

        For Each empresa In empresasValidas
            totalGeral += ContarXMLsEntrada(conn, empresa.Codigo, cod_fornecedor, dataInicial, dataFinal, incluirEmitidos, incluirCancelados, tipoEntrada)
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

            ExportarEntrada(conn, empresa.Codigo, cod_fornecedor, dataInicial, dataFinal, caminhoZipEmpresa, incluirEmitidos, incluirCancelados, tipoEntrada,
                Sub(processados, total)
                    totalProcessadoGeral += 1
                    atualizarProgresso?.Invoke(totalProcessadoGeral, totalGeral)
                End Sub)

            If File.Exists(caminhoZipEmpresa) Then
                arquivosGerados.Add(caminhoZipEmpresa)
            End If
        Next

        Return arquivosGerados
    End Function

    ''' <summary>
    ''' Conveniência pra quando só existe UM banco: gera os zips de empresa de
    ''' Entrada e já junta tudo no zip final, numa passada só. Usado pelo
    ''' agendamento automático, que chama isto uma vez por empresa/zip.
    ''' </summary>
    ''' <param name="tipoEntrada">1 = só Compras Próprias, 2 = só Devoluções, 3 = só Compras de Fornecedores, 0 = Próprias+Devoluções, 4 = as três.</param>
    Public Shared Sub ExportarTodasEmpresasEntrada(
        conn As NpgsqlConnection,
        empresas As List(Of EmpresaItem),
        cod_fornecedor As Integer,
        dataInicial As Date,
        dataFinal As Date,
        caminhoFinal As String,
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        tipoEntrada As Integer,
        Optional atualizarStatus As Action(Of String) = Nothing,
        Optional atualizarProgresso As Action(Of Integer, Integer) = Nothing)

        Dim pastaTemporaria As String = Path.Combine(Path.GetTempPath(), "ExportadorXML_" & Guid.NewGuid().ToString())
        Directory.CreateDirectory(pastaTemporaria)

        Try
            Dim arquivosGerados = GerarZipsPorEmpresaEntrada(conn, empresas, cod_fornecedor, dataInicial, dataFinal, pastaTemporaria,
                incluirEmitidos, incluirCancelados, tipoEntrada, atualizarStatus, atualizarProgresso)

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
