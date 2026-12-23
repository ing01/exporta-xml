Imports System.IO
Imports System.Threading
Imports Npgsql

''' <summary>
''' A exportação manual (botão "Exportar" da tela principal), sem nenhuma
''' dependência de tela: recebe tudo que o usuário escolheu em
''' <see cref="Parametros"/>, faz o trabalho e avisa o andamento por callbacks.
''' </summary>
''' <remarks>
''' Isso saiu de dentro do <c>FrmPrincipal</c> por dois motivos: a tela tinha
''' ~400 linhas de regra de exportação misturadas com controles, e a exportação
''' rodava na thread da interface, só "respirando" via <c>Application.DoEvents()</c>
''' (o que permitia cliques reentrantes). Agora a tela chama
''' <see cref="Executar"/> dentro de <c>Task.Run</c> e só recebe os avisos de
''' andamento — e o usuário pode cancelar pelo <see cref="CancellationToken"/>.
'''
''' Os callbacks de status e de progresso são chamados na thread de trabalho:
''' quem os fornece é responsável por levá-los à thread da interface (a tela usa
''' <see cref="Progress(Of T)"/> pra isso).
''' </remarks>
Public Class ExportacaoManual

    ''' <summary>
    ''' Quantos documentos entre um aviso de progresso e o próximo. Com dezenas de
    ''' milhares de documentos, avisar a tela a cada um deixaria a interface mais
    ''' lenta do que a própria exportação.
    ''' </summary>
    Private Const LoteProgresso As Integer = 25

    ''' <summary>Tudo o que o usuário escolheu na tela, já lido dos controles.</summary>
    Public Class Parametros
        ''' <summary>True = Saída (NFC-e/NFe); False = Entrada (compras).</summary>
        Public Property EhSaida As Boolean = True
        ''' <summary>Só Saída: 65 = NFC-e, 55 = NFe, 0 = ambos.</summary>
        Public Property Modelo As Integer
        Public Property Serie As String = ""
        Public Property AgruparPorSerie As Boolean
        Public Property CupomInicial As Integer?
        Public Property CupomFinal As Integer?
        ''' <summary>Só Entrada: 0 = todos os fornecedores.</summary>
        Public Property CodFornecedor As Integer
        ''' <summary>Só Entrada: ver <see cref="ExportadorXML.ExportarEntrada"/>.</summary>
        Public Property TipoEntrada As Integer
        ''' <summary>Empresa escolhida; Codigo=0 significa "Todas as empresas".</summary>
        Public Property Empresa As EmpresaItem
        ''' <summary>Bancos configurados — usados quando <see cref="Empresa"/> é "Todas as empresas".</summary>
        Public Property Conexoes As List(Of ConexaoBanco)
        Public Property DataInicial As Date
        Public Property DataFinal As Date
        Public Property IncluirEmitidos As Boolean
        Public Property IncluirCancelados As Boolean
        Public Property IncluirInutilizados As Boolean
        ''' <summary>Caminho completo do .zip de destino (criado do zero).</summary>
        Public Property CaminhoDestino As String
    End Class

    Public Class Resultado
        ''' <summary>Quantos documentos a contagem prévia esperava exportar.</summary>
        Public Property TotalXmls As Integer
        ''' <summary>Empresas efetivamente incluídas — usado no texto do e-mail.</summary>
        Public ReadOnly Property EmpresasExportadas As New List(Of EmpresaItem)
    End Class

    Private ReadOnly _p As Parametros
    Private ReadOnly _status As Action(Of String)
    Private ReadOnly _progresso As Action(Of Integer, Integer)
    Private ReadOnly _cancelamento As CancellationToken
    Private _processados As Integer
    Private _total As Integer

    Private Sub New(p As Parametros, status As Action(Of String), progresso As Action(Of Integer, Integer), cancelamento As CancellationToken)
        _p = p
        _status = status
        _progresso = progresso
        _cancelamento = cancelamento
    End Sub

    ''' <summary>
    ''' Executa a exportação. Pode demorar muito: chame fora da thread da interface.
    ''' </summary>
    ''' <param name="status">Mensagens tipo "Contando XMLs...", "Exportando...". Pode ser Nothing.</param>
    ''' <param name="progresso">(processados, total) — com (0, total) logo depois da contagem. Pode ser Nothing.</param>
    ''' <param name="cancelamento">
    ''' Se cancelado, a exportação para no próximo documento e lança
    ''' <see cref="OperationCanceledException"/>; quem chama apaga o ZIP parcial.
    ''' </param>
    Public Shared Function Executar(
        p As Parametros,
        status As Action(Of String),
        progresso As Action(Of Integer, Integer),
        cancelamento As CancellationToken) As Resultado

        Return New ExportacaoManual(p, status, progresso, cancelamento).Rodar()
    End Function

    Private Function Rodar() As Resultado
        Dim resultado As New Resultado()

        _status?.Invoke("Contando XMLs...")

        If _p.EhSaida Then
            If _p.Empresa.Codigo = 0 Then
                ExportarTodasAsEmpresas(
                    resultado,
                    Function(conn) ExportadorXML.ContarXMLs(
                        conn, 0, _p.DataInicial, _p.DataFinal,
                        _p.IncluirEmitidos, _p.IncluirCancelados, _p.IncluirInutilizados,
                        _p.Modelo, _p.CupomInicial, _p.CupomFinal, _p.Serie),
                    Function(conn, empresas, pasta) ExportadorXML.GerarZipsPorEmpresa(
                        conn, empresas, _p.DataInicial, _p.DataFinal, pasta,
                        _p.IncluirEmitidos, _p.IncluirCancelados, _p.IncluirInutilizados,
                        _p.Modelo, _p.CupomInicial, _p.CupomFinal, _p.Serie,
                        AddressOf AoMudarStatus, AddressOf AoProcessarDocumento, _p.AgruparPorSerie))
            Else
                ExportarUmaEmpresa(
                    resultado,
                    Function(conn) ExportadorXML.ContarXMLs(
                        conn, _p.Empresa.Codigo, _p.DataInicial, _p.DataFinal,
                        _p.IncluirEmitidos, _p.IncluirCancelados, _p.IncluirInutilizados,
                        _p.Modelo, _p.CupomInicial, _p.CupomFinal, _p.Serie),
                    Sub(conn)
                        ' ExportarSaida abre o zip de destino uma única vez e escreve
                        ' NFC-e e/ou NFe nele (ver comentário em ExportadorXML.ExportarSaida).
                        ExportadorXML.ExportarSaida(
                            conn, _p.Empresa.Codigo, _p.DataInicial, _p.DataFinal, _p.CaminhoDestino,
                            _p.IncluirEmitidos, _p.IncluirCancelados, _p.IncluirInutilizados,
                            _p.Modelo, _p.CupomInicial, _p.CupomFinal, _p.Serie,
                            AddressOf AoProcessarDocumento, _p.AgruparPorSerie)
                    End Sub)
            End If
        Else
            If _p.Empresa.Codigo = 0 Then
                ExportarTodasAsEmpresas(
                    resultado,
                    Function(conn) ExportadorXML.ContarXMLsEntrada(
                        conn, 0, _p.CodFornecedor, _p.DataInicial, _p.DataFinal,
                        _p.IncluirEmitidos, _p.IncluirCancelados, _p.TipoEntrada),
                    Function(conn, empresas, pasta) ExportadorXML.GerarZipsPorEmpresaEntrada(
                        conn, empresas, _p.CodFornecedor, _p.DataInicial, _p.DataFinal, pasta,
                        _p.IncluirEmitidos, _p.IncluirCancelados, _p.TipoEntrada,
                        AddressOf AoMudarStatus, AddressOf AoProcessarDocumento))
            Else
                ExportarUmaEmpresa(
                    resultado,
                    Function(conn) ExportadorXML.ContarXMLsEntrada(
                        conn, _p.Empresa.Codigo, _p.CodFornecedor, _p.DataInicial, _p.DataFinal,
                        _p.IncluirEmitidos, _p.IncluirCancelados, _p.TipoEntrada),
                    Sub(conn)
                        ' ExportarEntrada abre o zip de destino uma única vez e escreve
                        ' os tipos aplicáveis nele.
                        ExportadorXML.ExportarEntrada(
                            conn, _p.Empresa.Codigo, _p.CodFornecedor, _p.DataInicial, _p.DataFinal, _p.CaminhoDestino,
                            _p.IncluirEmitidos, _p.IncluirCancelados, _p.TipoEntrada,
                            AddressOf AoProcessarDocumento)
                    End Sub)
            End If
        End If

        resultado.TotalXmls = _total
        _progresso?.Invoke(_total, _total)

        Return resultado
    End Function

    ''' <summary>
    ''' "Todas as empresas" (de todos os bancos configurados): gera os zips de empresa
    ''' de TODOS os bancos numa lista só e junta tudo no zip final com UMA ÚNICA
    ''' chamada a <see cref="ExportadorXML.MesclarZipsDeEmpresas"/> — o zip final é
    ''' recriado a cada chamada, então chamar uma vez por banco perderia os bancos anteriores.
    ''' </summary>
    Private Sub ExportarTodasAsEmpresas(
        resultado As Resultado,
        contar As Func(Of NpgsqlConnection, Integer),
        gerar As Func(Of NpgsqlConnection, List(Of EmpresaItem), String, List(Of String)))

        Dim conexoesAbertas As New List(Of NpgsqlConnection)
        Dim pastaTemporariaSessao As String = Path.Combine(Path.GetTempPath(), "ExportadorXML_" & Guid.NewGuid().ToString())
        Directory.CreateDirectory(pastaTemporariaSessao)

        Try
            Dim empresasPorConexao As New List(Of (Conn As NpgsqlConnection, Empresas As List(Of EmpresaItem)))

            For Each banco As ConexaoBanco In _p.Conexoes
                _cancelamento.ThrowIfCancellationRequested()

                Dim conn = Conexao.Abrir(banco.Servidor, banco.Porta, banco.Banco, banco.Usuario, banco.Senha)
                conexoesAbertas.Add(conn)

                _total += contar(conn)

                Dim empresasDaConexao = EmpresaService.Listar(conn).Where(Function(emp) emp.Codigo <> 0).ToList()
                empresasPorConexao.Add((conn, empresasDaConexao))
                resultado.EmpresasExportadas.AddRange(empresasDaConexao)
            Next

            IniciarProgresso()

            Dim arquivosGerados As New List(Of String)
            Dim indiceBanco As Integer = 0

            For Each item In empresasPorConexao
                _cancelamento.ThrowIfCancellationRequested()

                indiceBanco += 1
                Dim pastaBanco As String = Path.Combine(pastaTemporariaSessao, "banco" & indiceBanco)
                Directory.CreateDirectory(pastaBanco)

                arquivosGerados.AddRange(gerar(item.Conn, item.Empresas, pastaBanco))
            Next

            _cancelamento.ThrowIfCancellationRequested()
            _status?.Invoke("Montando ZIP final...")
            ExportadorXML.MesclarZipsDeEmpresas(_p.CaminhoDestino, arquivosGerados)
        Finally
            For Each conn In conexoesAbertas
                conn.Dispose()
            Next

            ApagarPastaTemporaria(pastaTemporariaSessao)
        End Try
    End Sub

    ''' <summary>Uma empresa só: conta, avisa o total e exporta direto pro zip de destino.</summary>
    Private Sub ExportarUmaEmpresa(
        resultado As Resultado,
        contar As Func(Of NpgsqlConnection, Integer),
        exportar As Action(Of NpgsqlConnection))

        Dim banco As ConexaoBanco = _p.Empresa.Conexao
        resultado.EmpresasExportadas.Add(_p.Empresa)

        Using conn = Conexao.Abrir(banco.Servidor, banco.Porta, banco.Banco, banco.Usuario, banco.Senha)
            _total = contar(conn)

            IniciarProgresso()
            exportar(conn)
        End Using
    End Sub

    Private Sub IniciarProgresso()
        _progresso?.Invoke(0, _total)
        _status?.Invoke("Exportando...")
    End Sub

    Private Sub AoMudarStatus(texto As String)
        _cancelamento.ThrowIfCancellationRequested()
        _status?.Invoke(texto)
    End Sub

    ''' <summary>
    ''' Chamado pelo exportador a cada documento escrito. É também aqui que o
    ''' cancelamento é percebido (lança e interrompe o loop de exportação).
    ''' </summary>
    Private Sub AoProcessarDocumento(processadosNaEmpresa As Integer, totalDaEmpresa As Integer)
        _cancelamento.ThrowIfCancellationRequested()

        _processados += 1

        If _processados Mod LoteProgresso = 0 OrElse _processados >= _total Then
            _progresso?.Invoke(Math.Min(_processados, _total), _total)
        End If
    End Sub

    Private Shared Sub ApagarPastaTemporaria(pasta As String)
        If Not Directory.Exists(pasta) Then Return

        Try
            Directory.Delete(pasta, True)
        Catch ex As Exception
            ' Se algum arquivo estiver em uso, não interrompe a exportação (que já deu certo).
            LogService.RegistrarFalhaTolerada($"Não foi possível apagar a pasta temporária {pasta}", ex)
        End Try
    End Sub

End Class
