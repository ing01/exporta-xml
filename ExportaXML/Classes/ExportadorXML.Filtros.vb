Imports Npgsql

''' <summary>
''' Pedaços de SQL e parâmetros que se repetiam em todas as consultas do
''' exportador (exportar, contar e pesquisar). Ficam num lugar só porque as três
''' operações PRECISAM concordar: se a pesquisa mostra N documentos, a contagem
''' (barra de progresso) e a exportação têm que usar exatamente os mesmos filtros —
''' já houve divergência entre elas por cada uma ter a sua própria cópia do SQL.
''' </summary>
Partial Public Class ExportadorXML

    ''' <summary>
    ''' Filtro de status da NFC-e (tabela <c>cupons</c>): emitida, cancelada ou
    ''' inutilizada. Devolve "" quando os três estão marcados (sem filtro).
    ''' </summary>
    Private Shared Function FiltroStatusNfce(
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        incluirInutilizados As Boolean) As String

        If incluirEmitidos AndAlso incluirCancelados AndAlso incluirInutilizados Then Return ""

        Dim filtros As New List(Of String)

        If incluirEmitidos Then
            filtros.Add("(TRIM(COALESCE(cancelado,''))<>'S' AND TRIM(COALESCE(inutilizada,''))<>'S')")
        End If

        If incluirCancelados Then
            filtros.Add("TRIM(COALESCE(cancelado,''))='S'")
        End If

        If incluirInutilizados Then
            filtros.Add("TRIM(COALESCE(inutilizada,''))='S'")
        End If

        ' Nenhum status marcado: não traz nada (em vez de gerar um SQL inválido).
        If filtros.Count = 0 Then Return " AND FALSE"

        Return " AND (" & String.Join(" OR ", filtros) & ")"
    End Function

    ''' <summary>
    ''' Filtro de status da NF-e (tabela <c>vendas</c>): emitida, cancelada ou
    ''' inutilizada. Devolve "" quando os três estão marcados (sem filtro).
    ''' </summary>
    ''' <remarks>
    ''' Cancelada = protocolo de cancelamento preenchido (<c>nfe_protocan</c>).
    ''' Inutilizada = <c>cod_status</c> 15 ("INUTILIZADO" no cadastro de status do
    ''' sistema) — a NF-e inutilizada NÃO tem protocolo de cancelamento, por isso
    ''' antes aparecia como "EMITIDA". Denegada (<c>cod_status</c> 14) não tem
    ''' caixa própria na tela e entra junto com as emitidas.
    ''' </remarks>
    Private Shared Function FiltroStatusNfe(
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        incluirInutilizados As Boolean) As String

        If incluirEmitidos AndAlso incluirCancelados AndAlso incluirInutilizados Then Return ""

        Dim filtros As New List(Of String)

        If incluirEmitidos Then
            filtros.Add("(COALESCE(nfe_protocan,'')='' AND COALESCE(cod_status,0)<>15)")
        End If

        If incluirCancelados Then
            filtros.Add("COALESCE(nfe_protocan,'')<>''")
        End If

        If incluirInutilizados Then
            filtros.Add("(COALESCE(nfe_protocan,'')='' AND COALESCE(cod_status,0)=15)")
        End If

        If filtros.Count = 0 Then Return " AND FALSE"

        Return " AND (" & String.Join(" OR ", filtros) & ")"
    End Function

    ''' <summary>
    ''' Filtro emitida/cancelada de documentos que marcam o cancelamento pelo
    ''' protocolo de cancelamento (<c>nfe_protocan</c> preenchido): NFe, compras e
    ''' devoluções. Só filtra quando exatamente UM dos dois está marcado.
    ''' </summary>
    ''' <param name="coluna">Coluna do protocolo, com alias se a consulta tiver (ex.: "c.nfe_protocan").</param>
    Private Shared Function FiltroCancelamento(
        incluirEmitidos As Boolean,
        incluirCancelados As Boolean,
        Optional coluna As String = "nfe_protocan") As String

        If incluirEmitidos Xor incluirCancelados Then
            Return If(incluirEmitidos,
                      $" AND COALESCE({coluna},'') = ''",
                      $" AND COALESCE({coluna},'') <> ''")
        End If

        Return ""
    End Function

    ''' <summary>Filtro de empresa; "" para todas (<paramref name="cod_empresa"/> = 0).</summary>
    Private Shared Function FiltroEmpresa(cod_empresa As Integer, Optional coluna As String = "cod_empresa") As String
        Return If(cod_empresa <> 0, $" AND {coluna} = @empresa", "")
    End Function

    ''' <summary>Filtro de fornecedor; "" para todos (<paramref name="cod_fornecedor"/> = 0).</summary>
    Private Shared Function FiltroFornecedor(cod_fornecedor As Integer, Optional coluna As String = "cod_fornecedor") As String
        Return If(cod_fornecedor <> 0, $" AND {coluna} = @fornecedor", "")
    End Function

    ''' <summary>Filtro de série; só existe se a série foi informada.</summary>
    ''' <param name="expressaoSerie">Coluna (ou expressão) da série — NFC-e precisa de CAST, pois <c>serie_nfce</c> é inteiro.</param>
    Private Shared Function FiltroSerie(serie As String, expressaoSerie As String) As String
        Return If(String.IsNullOrWhiteSpace(serie), "", $" AND {expressaoSerie} = @serie")
    End Function

    ''' <summary>Filtro da faixa de números (cupom inicial/final); parâmetros nulos = sem limite.</summary>
    Private Shared Function FiltroFaixaDocumento(colunaNumero As String) As String
        Return $" AND (@cupomInicial::integer IS NULL OR {colunaNumero} >= @cupomInicial::integer)" &
               $" AND (@cupomFinal::integer IS NULL OR {colunaNumero} <= @cupomFinal::integer)"
    End Function

    ''' <summary>Parâmetros de período e empresa (@inicio, @fim e, se houver, @empresa).</summary>
    Private Shared Sub AdicionarParametrosPeriodo(
        cmd As NpgsqlCommand,
        dataInicial As Date,
        dataFinal As Date,
        cod_empresa As Integer)

        cmd.Parameters.AddWithValue("@inicio", dataInicial.Date)
        cmd.Parameters.AddWithValue("@fim", dataFinal.Date.AddDays(1))

        If cod_empresa <> 0 Then
            cmd.Parameters.AddWithValue("@empresa", cod_empresa)
        End If
    End Sub

    ''' <summary>Parâmetros da faixa de números e da série (@cupomInicial, @cupomFinal e, se houver, @serie).</summary>
    Private Shared Sub AdicionarParametrosDocumento(
        cmd As NpgsqlCommand,
        cupomInicial As Integer?,
        cupomFinal As Integer?,
        serie As String)

        cmd.Parameters.AddWithValue("@cupomInicial", If(cupomInicial.HasValue, CType(cupomInicial.Value, Object), DBNull.Value))
        cmd.Parameters.AddWithValue("@cupomFinal", If(cupomFinal.HasValue, CType(cupomFinal.Value, Object), DBNull.Value))

        If Not String.IsNullOrWhiteSpace(serie) Then
            cmd.Parameters.AddWithValue("@serie", serie.Trim())
        End If
    End Sub

    ''' <summary>Parâmetros de período, empresa e fornecedor das notas de Entrada.</summary>
    Private Shared Sub AdicionarParametrosEntrada(
        cmd As NpgsqlCommand,
        dataInicial As Date,
        dataFinal As Date,
        cod_empresa As Integer,
        cod_fornecedor As Integer)

        AdicionarParametrosPeriodo(cmd, dataInicial, dataFinal, cod_empresa)

        If cod_fornecedor <> 0 Then
            cmd.Parameters.AddWithValue("@fornecedor", cod_fornecedor)
        End If
    End Sub

End Class
