Imports System.IO
Imports System.Net.Http
Imports System.Security.Cryptography.X509Certificates
Imports System.Text
Imports System.Text.RegularExpressions
Imports System.Threading
Imports System.Xml.Linq
Imports Npgsql

''' <summary>
''' "Gerar XML": para NFC-e emitidas que ficaram SEM <c>xml_autorizado</c> no banco, consulta
''' a SEFAZ (serviço NFeConsultaProtocolo4) e, se ela confirmar que a nota foi AUTORIZADA,
''' monta o XML final (<c>nfeProc</c> = NFe assinada + protocolo) e grava no cupom.
''' </summary>
''' <remarks>
''' Segurança — só grava quando TODAS as conferências passam:
''' - o cupom não está cancelado/inutilizado e <c>xml_autorizado</c> está vazio;
''' - existe o XML assinado em <c>xml_gerado</c> e a chave dele é a mesma de <c>chave_cfe</c>;
''' - a SEFAZ responde cStat 100 (Autorizado o uso) para essa chave;
''' - o resumo (digVal) do protocolo é igual ao DigestValue da assinatura da NFe — prova que o
'''   protocolo pertence a ESSE XML, e não a outro com a mesma chave;
''' - o UPDATE só afeta a linha se <c>xml_autorizado</c> ainda estiver vazio.
''' A NFe assinada NÃO é reformatada (qualquer byte alterado quebraria a assinatura): o
''' nfeProc é montado por inserção de texto. Qualquer falha em um documento não grava nada
''' nele e não interrompe os demais. Só consulta a SEFAZ e grava nas 2 colunas citadas.
''' Hoje só trata SP (UF 35).
''' </remarks>
Public Class GeradorXML

    Private Sub New()
    End Sub

    Private Const UrlProducao As String = "https://nfce.fazenda.sp.gov.br/ws/NFeConsultaProtocolo4.asmx"
    Private Const UrlHomologacao As String = "https://homologacao.nfce.fazenda.sp.gov.br/ws/NFeConsultaProtocolo4.asmx"
    Private Const NsNfe As String = "http://www.portalfiscal.inf.br/nfe"

    Public Class Falha
        Public Property Documento As String
        Public Property Motivo As String
    End Class

    Public Class Resultado
        Public Property Gerados As Integer
        Public ReadOnly Property Falhas As New List(Of Falha)
    End Class

    ''' <summary>
    ''' Tenta gerar o XML de cada chave informada. <paramref name="chaves"/> são as
    ''' <c>chave_cfe</c> das linhas "EMITIDA (SEM XML)" da grade; cada chave é procurada em
    ''' todas as conexões informadas.
    ''' </summary>
    Public Shared Function Executar(
        conexoes As IEnumerable(Of ConexaoBanco),
        chaves As IEnumerable(Of String),
        progresso As Action(Of Integer, Integer),
        cancelamento As CancellationToken) As Resultado

        Dim resultado As New Resultado()
        Dim pendentes As New HashSet(Of String)(
            chaves.Where(Function(c) Not String.IsNullOrWhiteSpace(c)).Select(Function(c) c.Trim()))
        Dim total As Integer = pendentes.Count
        Dim processados As Integer = 0

        progresso?.Invoke(0, total)

        For Each banco In conexoes
            If pendentes.Count = 0 Then Exit For
            cancelamento.ThrowIfCancellationRequested()

            Using conn = Conexao.Abrir(banco.Servidor, banco.Porta, banco.Banco, banco.Usuario, banco.Senha)
                Dim cupons = LerCupons(conn, pendentes)
                Dim certificados As New Dictionary(Of Integer, X509Certificate2)

                Try
                    For Each cupom In cupons
                        cancelamento.ThrowIfCancellationRequested()
                        pendentes.Remove(cupom.Chave)

                        Try
                            GerarUm(conn, cupom, certificados, cancelamento)
                            resultado.Gerados += 1
                            LogService.RegistrarAtividade($"Gerar XML: COO {cupom.Coo} (chave {cupom.Chave}) -> XML autorizado gravado")
                        Catch ex As OperationCanceledException
                            Throw
                        Catch ex As MotivoException
                            resultado.Falhas.Add(New Falha With {.Documento = cupom.Coo, .Motivo = ex.Message})
                            LogService.RegistrarAtividade($"Gerar XML: COO {cupom.Coo} (chave {cupom.Chave}) -> NÃO gerado: {ex.Message}")
                        Catch ex As Exception
                            Dim motivo As String = ErroAmigavel.Traduzir(ex)
                            resultado.Falhas.Add(New Falha With {.Documento = cupom.Coo, .Motivo = motivo})
                            LogService.RegistrarAtividade($"Gerar XML: COO {cupom.Coo} (chave {cupom.Chave}) -> ERRO: {motivo} | Técnico: {ex}")
                        End Try

                        processados += 1
                        progresso?.Invoke(processados, total)
                    Next
                Finally
                    For Each cert In certificados.Values
                        cert?.Dispose()
                    Next
                End Try
            End Using
        Next

        For Each naoAchada In pendentes
            resultado.Falhas.Add(New Falha With {.Documento = naoAchada, .Motivo = "Cupom não encontrado nos bancos configurados."})
        Next

        Return resultado
    End Function

    ' ------------------------------------------------------------------

    ''' <summary>Falha esperada, com texto já pronto pra mostrar ao usuário.</summary>
    Private Class MotivoException
        Inherits Exception
        Public Sub New(mensagem As String)
            MyBase.New(mensagem)
        End Sub
    End Class

    Private Class CupomLido
        Public Property Chave As String
        Public Property Coo As String
        Public Property CodEmpresa As Integer
        Public Property XmlGerado As String
        Public Property XmlAutorizado As String
        Public Property Cancelado As String
        Public Property Inutilizada As String
    End Class

    Private Shared Function LerCupons(conn As NpgsqlConnection, chaves As IEnumerable(Of String)) As List(Of CupomLido)
        Dim lista As New List(Of CupomLido)

        Using cmd As New NpgsqlCommand(
            "SELECT TRIM(chave_cfe), CAST(coo AS VARCHAR), cod_empresa, xml_gerado, xml_autorizado,
                    COALESCE(cancelado,''), COALESCE(inutilizada,'')
             FROM cupons
             WHERE TRIM(chave_cfe) = ANY(@chaves)", conn)
            cmd.Parameters.AddWithValue("@chaves", chaves.ToArray())

            Using rd = cmd.ExecuteReader()
                While rd.Read()
                    lista.Add(New CupomLido With {
                        .Chave = rd.GetString(0),
                        .Coo = If(rd.IsDBNull(1), "", rd.GetString(1)),
                        .CodEmpresa = If(rd.IsDBNull(2), 0, rd.GetInt32(2)),
                        .XmlGerado = If(rd.IsDBNull(3), "", rd.GetString(3)),
                        .XmlAutorizado = If(rd.IsDBNull(4), "", rd.GetString(4)),
                        .Cancelado = rd.GetString(5).Trim(),
                        .Inutilizada = rd.GetString(6).Trim()
                    })
                End While
            End Using
        End Using

        Return lista
    End Function

    Private Shared Sub GerarUm(
        conn As NpgsqlConnection,
        cupom As CupomLido,
        certificados As Dictionary(Of Integer, X509Certificate2),
        cancelamento As CancellationToken)

        ' 1) Pré-condições do cupom
        If cupom.Inutilizada = "S" Then Throw New MotivoException("Cupom inutilizado.")
        If cupom.Cancelado = "S" Then Throw New MotivoException("Cupom cancelado.")
        If Not String.IsNullOrWhiteSpace(cupom.XmlAutorizado) Then Throw New MotivoException("Cupom já possui XML autorizado.")
        If String.IsNullOrWhiteSpace(cupom.XmlGerado) Then Throw New MotivoException("Cupom sem XML assinado (xml_gerado) para consultar.")

        ' 2) NFe assinada
        Dim nfeTexto As String = Regex.Replace(cupom.XmlGerado.Trim(), "^\s*<\?xml[^>]*\?>", "").Trim()

        If nfeTexto.Contains("<protNFe") OrElse nfeTexto.Contains("<nfeProc") Then
            Throw New MotivoException("O XML assinado já contém protocolo; formato inesperado.")
        End If

        Dim nfe As XElement
        Try
            nfe = XElement.Parse(nfeTexto)
        Catch ex As Exception
            Throw New MotivoException("O XML assinado do cupom está corrompido.")
        End Try

        If nfe.Name.LocalName <> "NFe" Then Throw New MotivoException("O XML assinado não é uma NFe.")

        Dim infNFe = nfe.Descendants().FirstOrDefault(Function(x) x.Name.LocalName = "infNFe")
        Dim idTexto As String = infNFe?.Attribute("Id")?.Value
        If idTexto Is Nothing OrElse Not idTexto.StartsWith("NFe") Then Throw New MotivoException("NFe sem identificador (Id).")
        Dim chaveXml As String = idTexto.Substring(3)

        If chaveXml <> cupom.Chave Then
            Throw New MotivoException("A chave do XML assinado é diferente da chave do cupom.")
        End If

        Dim digestNfe As String = nfe.Descendants().
            FirstOrDefault(Function(x) x.Name.LocalName = "DigestValue")?.Value?.Trim()
        If String.IsNullOrEmpty(digestNfe) Then Throw New MotivoException("O XML não está assinado (sem DigestValue).")

        Dim tpAmb As String = infNFe.Descendants().FirstOrDefault(Function(x) x.Name.LocalName = "tpAmb")?.Value?.Trim()
        Dim cUF As String = infNFe.Descendants().FirstOrDefault(Function(x) x.Name.LocalName = "cUF")?.Value?.Trim()

        If cUF <> "35" Then Throw New MotivoException($"UF {cUF} ainda não suportada (somente SP).")
        If tpAmb <> "1" AndAlso tpAmb <> "2" Then Throw New MotivoException("Ambiente (tpAmb) inválido no XML.")

        ' 3) Certificado da empresa
        Dim cert As X509Certificate2 = Nothing
        If Not certificados.TryGetValue(cupom.CodEmpresa, cert) Then
            cert = CarregarCertificado(conn, cupom.CodEmpresa)
            certificados(cupom.CodEmpresa) = cert
        End If

        ' 4) Consulta na SEFAZ
        Dim resposta As XElement = ConsultarSefaz(cert, If(tpAmb = "1", UrlProducao, UrlHomologacao), tpAmb, cupom.Chave, cancelamento)

        Dim cStatRet As String = resposta.Elements().FirstOrDefault(Function(x) x.Name.LocalName = "cStat")?.Value?.Trim()
        Dim xMotivo As String = resposta.Elements().FirstOrDefault(Function(x) x.Name.LocalName = "xMotivo")?.Value?.Trim()

        If cStatRet <> "100" Then
            Throw New MotivoException($"SEFAZ respondeu {cStatRet} - {xMotivo}. Nada foi gravado.")
        End If

        Dim protNFe = resposta.Elements().FirstOrDefault(Function(x) x.Name.LocalName = "protNFe")
        If protNFe Is Nothing Then Throw New MotivoException("A SEFAZ não devolveu o protocolo.")

        Dim infProt = protNFe.Elements().FirstOrDefault(Function(x) x.Name.LocalName = "infProt")
        Dim Campo = Function(nome As String) As String
                        Return infProt?.Elements().FirstOrDefault(Function(x) x.Name.LocalName = nome)?.Value?.Trim()
                    End Function

        If Campo("cStat") <> "100" Then Throw New MotivoException($"Protocolo com situação {Campo("cStat")}; esperado 100.")
        If Campo("chNFe") <> cupom.Chave Then Throw New MotivoException("O protocolo é de outra chave.")
        If Campo("tpAmb") <> tpAmb Then Throw New MotivoException("O protocolo é de outro ambiente.")
        If String.IsNullOrEmpty(Campo("nProt")) Then Throw New MotivoException("Protocolo sem número.")
        If Campo("digVal") <> digestNfe Then
            Throw New MotivoException("O resumo (digVal) do protocolo não confere com a assinatura do XML do cupom. Nada foi gravado.")
        End If

        ' 5) Monta o nfeProc sem reformatar a NFe assinada
        Dim protTexto As String = protNFe.ToString(SaveOptions.DisableFormatting)
        Dim posFimTag As Integer = protTexto.IndexOf(">"c)
        Dim declNs As String = $" xmlns=""{NsNfe}"""
        Dim posNs As Integer = protTexto.IndexOf(declNs, StringComparison.Ordinal)
        If posNs >= 0 AndAlso posNs < posFimTag Then
            protTexto = protTexto.Remove(posNs, declNs.Length)
        End If

        Dim xmlFinal As String =
            $"<?xml version=""1.0"" encoding=""UTF-8""?><nfeProc versao=""4.00"" xmlns=""{NsNfe}"">{nfeTexto}{protTexto}</nfeProc>"

        Try
            Dim conferido = XElement.Parse(xmlFinal)
            If Not xmlFinal.Contains(nfeTexto) OrElse conferido.Elements().Count() <> 2 Then
                Throw New MotivoException("Falha ao montar o XML final.")
            End If
        Catch ex As MotivoException
            Throw
        Catch ex As Exception
            Throw New MotivoException("O XML montado ficou inválido; nada foi gravado.")
        End Try

        ' 6) Grava (só se continuar sem XML autorizado)
        Using tx = conn.BeginTransaction()
            Using cmd As New NpgsqlCommand(
                "UPDATE cupons
                 SET xml_autorizado = @xml, protocolo_nfce = @prot
                 WHERE TRIM(chave_cfe) = @chave
                   AND COALESCE(xml_autorizado,'') = ''
                   AND TRIM(COALESCE(cancelado,'')) <> 'S'
                   AND TRIM(COALESCE(inutilizada,'')) <> 'S'", conn, tx)
                cmd.Parameters.AddWithValue("@xml", xmlFinal)
                cmd.Parameters.AddWithValue("@prot", Campo("nProt"))
                cmd.Parameters.AddWithValue("@chave", cupom.Chave)

                If cmd.ExecuteNonQuery() <> 1 Then
                    tx.Rollback()
                    Throw New MotivoException("O cupom mudou durante a geração (não foi gravado).")
                End If
            End Using
            tx.Commit()
        End Using
    End Sub

    ''' <summary>
    ''' Lê o certificado A1 da empresa em <c>conf_acbr_padrao_dfe</c>. Aceita o conteúdo do
    ''' PFX em Base64 (<c>dadospfx</c>) ou o caminho do arquivo (<c>arquivopfx</c>/<c>dadospfx</c>).
    ''' </summary>
    Private Shared Function CarregarCertificado(conn As NpgsqlConnection, codEmpresa As Integer) As X509Certificate2
        Dim arquivo As String = Nothing
        Dim dados As String = Nothing
        Dim senha As String = Nothing
        Dim achou As Boolean = False

        Using cmd As New NpgsqlCommand(
            "SELECT arquivopfx, dadospfx, senha FROM conf_acbr_padrao_dfe
             ORDER BY (cod_empresa = @e) DESC NULLS LAST LIMIT 1", conn)
            cmd.Parameters.AddWithValue("@e", codEmpresa)
            Using rd = cmd.ExecuteReader()
                If rd.Read() Then
                    achou = True
                    arquivo = If(rd.IsDBNull(0), "", rd.GetString(0).Trim())
                    dados = If(rd.IsDBNull(1), "", rd.GetString(1).Trim())
                    senha = If(rd.IsDBNull(2), "", rd.GetString(2))
                End If
            End Using
        End Using

        If Not achou Then Throw New MotivoException("Certificado digital não configurado no sistema (conf_acbr_padrao_dfe).")

        Dim bytes As Byte() = Nothing

        For Each candidato In {arquivo, dados}
            If String.IsNullOrWhiteSpace(candidato) Then Continue For

            If candidato.Length < 260 AndAlso File.Exists(candidato) Then
                bytes = File.ReadAllBytes(candidato)
                Exit For
            End If
        Next

        If bytes Is Nothing AndAlso Not String.IsNullOrWhiteSpace(dados) Then
            Try
                Dim b = Convert.FromBase64String(dados)
                If b.Length > 100 Then bytes = b
            Catch
            End Try
        End If

        If bytes Is Nothing Then
            Throw New MotivoException(
                $"Arquivo do certificado não encontrado neste computador ({arquivo}). " &
                "Execute o Gerar XML na máquina onde o certificado está instalado.")
        End If

        Dim cert As X509Certificate2
        Try
            cert = X509CertificateLoader.LoadPkcs12(bytes, senha)
        Catch ex As Exception
            Throw New MotivoException("Não foi possível abrir o certificado digital (senha ou arquivo inválido).")
        End Try

        If DateTime.Now > cert.NotAfter Then
            cert.Dispose()
            Throw New MotivoException($"Certificado digital vencido em {cert.NotAfter:dd/MM/yyyy}.")
        End If

        Return cert
    End Function

    ''' <summary>Consulta a situação da NFC-e na SEFAZ e devolve o retConsSitNFe.</summary>
    Private Shared Function ConsultarSefaz(
        cert As X509Certificate2,
        url As String,
        tpAmb As String,
        chave As String,
        cancelamento As CancellationToken) As XElement

        Dim envelope As String =
            "<?xml version=""1.0"" encoding=""utf-8""?>" &
            "<soap12:Envelope xmlns:soap12=""http://www.w3.org/2003/05/soap-envelope"">" &
            "<soap12:Body>" &
            "<nfeDadosMsg xmlns=""http://www.portalfiscal.inf.br/nfe/wsdl/NFeConsultaProtocolo4"">" &
            $"<consSitNFe versao=""4.00"" xmlns=""{NsNfe}"">" &
            $"<tpAmb>{tpAmb}</tpAmb><xServ>CONSULTAR</xServ><chNFe>{chave}</chNFe>" &
            "</consSitNFe></nfeDadosMsg></soap12:Body></soap12:Envelope>"

        Dim handler As New HttpClientHandler()
        handler.ClientCertificates.Add(cert)

        Using client As New HttpClient(handler) With {.Timeout = TimeSpan.FromSeconds(40)}
            Using req As New HttpRequestMessage(HttpMethod.Post, url)
                req.Content = New StringContent(envelope, Encoding.UTF8, "application/soap+xml")
                req.Content.Headers.ContentType =
                    New Net.Http.Headers.MediaTypeHeaderValue("application/soap+xml") With {.CharSet = "utf-8"}

                Dim texto As String
                Try
                    Using resp = client.Send(req, cancelamento)
                        Using leitor As New StreamReader(resp.Content.ReadAsStream(cancelamento), Encoding.UTF8)
                            texto = leitor.ReadToEnd()
                        End Using

                        If Not resp.IsSuccessStatusCode AndAlso String.IsNullOrWhiteSpace(texto) Then
                            Throw New MotivoException($"SEFAZ respondeu HTTP {CInt(resp.StatusCode)}.")
                        End If
                    End Using
                Catch ex As OperationCanceledException When Not cancelamento.IsCancellationRequested
                    Throw New MotivoException("A SEFAZ não respondeu a tempo (tempo esgotado).")
                Catch ex As HttpRequestException
                    Throw New MotivoException("Não foi possível conectar à SEFAZ: " & ex.Message)
                End Try

                Try
                    Dim doc = XDocument.Parse(texto)
                    Dim ret = doc.Descendants().FirstOrDefault(Function(x) x.Name.LocalName = "retConsSitNFe")
                    If ret Is Nothing Then Throw New MotivoException("Resposta inesperada da SEFAZ.")
                    Return ret
                Catch ex As MotivoException
                    Throw
                Catch ex As Exception
                    Throw New MotivoException("Resposta inválida da SEFAZ.")
                End Try
            End Using
        End Using
    End Function

End Class
