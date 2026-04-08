using System.Net;
using System.Text;
using System.Xml.Linq;
using ETDucky.Gateway.Models;

namespace ETDucky.Gateway.AmtClient;

public class WsManClient
{
    private readonly ILogger<WsManClient> _logger;

    public WsManClient(ILogger<WsManClient> logger)
    {
        _logger = logger;
    }

    /// <summary>WS-Management Get with selector set in the header (authenticated).</summary>
    public async Task<XDocument?> TryGetAsync(
        string ip,
        int port,
        bool useTls,
        string resourceUri,
        IReadOnlyList<(string Name, string Value)> selectors,
        AmtCredentialPayload credentials,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        try
        {
            var soap = BuildGetEnvelope(ip, port, useTls, resourceUri, selectors);
            return await InvokeSoapAsync(ip, port, useTls, soap, credentials, timeoutMs, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WS-Man Get failed for {Resource} on {Target}:{Port}", resourceUri, ip, port);
            return null;
        }
    }

    /// <summary>Enumerate + Pull all instances for a resource URI (authenticated).</summary>
    public async Task<IReadOnlyList<XElement>> EnumerateInstancesAsync(
        string ip,
        int port,
        bool useTls,
        string resourceUri,
        AmtCredentialPayload credentials,
        int perCallTimeoutMs,
        CancellationToken cancellationToken,
        int maxPullRounds = 32)
    {
        var collected = new List<XElement>();
        try
        {
            var enumerateSoap = BuildEnumerateEnvelope(ip, port, useTls, resourceUri);
            var enumDoc = await InvokeSoapAsync(ip, port, useTls, enumerateSoap, credentials, perCallTimeoutMs, cancellationToken);
            if (IsSoapFault(enumDoc))
            {
                return collected;
            }

            var context = FirstDescendantText(enumDoc, "EnumerationContext");
            if (string.IsNullOrWhiteSpace(context))
            {
                return collected;
            }

            for (var i = 0; i < maxPullRounds; i++)
            {
                var pullSoap = BuildPullEnvelope(ip, port, useTls, resourceUri, context);
                var pullDoc = await InvokeSoapAsync(ip, port, useTls, pullSoap, credentials, perCallTimeoutMs, cancellationToken);
                if (IsSoapFault(pullDoc))
                {
                    break;
                }

                collected.AddRange(ExtractPullItems(pullDoc));

                if (HasEndOfSequence(pullDoc))
                {
                    break;
                }

                var next = FirstDescendantText(pullDoc, "EnumerationContext");
                if (string.IsNullOrWhiteSpace(next))
                {
                    break;
                }

                context = next;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WS-Man Enumerate/Pull failed for {Resource} on {Target}:{Port}", resourceUri, ip, port);
        }

        return collected;
    }

    public async Task<IdentifyResult?> IdentifyAsync(string ip, int port, bool useTls, int timeoutMs, CancellationToken cancellationToken)
    {
        var scheme = useTls ? "https" : "http";
        var url = $"{scheme}://{ip}:{port}/wsman";
        var soap = BuildIdentifyEnvelope();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(500, timeoutMs)));

        var handler = new HttpClientHandler();
        if (useTls)
        {
            handler.ServerCertificateCustomValidationCallback = static (_, _, _, _) => true;
        }
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(Math.Max(500, timeoutMs)) };
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(soap, Encoding.UTF8, "application/soap+xml")
        };
        using var resp = await http.SendAsync(req, linkedCts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var xml = await resp.Content.ReadAsStringAsync(linkedCts.Token);
        return ParseIdentifyResponse(xml);
    }

    public async Task<XDocument> InvokeSoapAsync(
        string ip,
        int port,
        bool useTls,
        string soapEnvelope,
        AmtCredentialPayload credentials,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var handler = new HttpClientHandler
        {
            Credentials = new NetworkCredential(credentials.Username, credentials.Password),
            PreAuthenticate = true
        };

        if (useTls)
        {
            // Intel AMT commonly uses self-signed certificates in private networks.
            handler.ServerCertificateCustomValidationCallback = static (_, _, _, _) => true;
        }

        using var http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMilliseconds(Math.Max(1000, timeoutMs))
        };

        var scheme = useTls ? "https" : "http";
        var url = $"{scheme}://{ip}:{port}/wsman";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(soapEnvelope, Encoding.UTF8, "application/soap+xml")
        };

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1000, timeoutMs)));
        using var resp = await http.SendAsync(req, linkedCts.Token);
        var payload = await resp.Content.ReadAsStringAsync(linkedCts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"WS-Man call failed ({(int)resp.StatusCode}): {payload}");
        }

        return XDocument.Parse(payload);
    }

    private static string BuildGetEnvelope(
        string ip,
        int port,
        bool useTls,
        string resourceUri,
        IReadOnlyList<(string Name, string Value)> selectors)
    {
        var scheme = useTls ? "https" : "http";
        var selectorXml = new StringBuilder();
        foreach (var (name, value) in selectors)
        {
            selectorXml.Append("<w:Selector Name=\"")
                .Append(XmlEscapeAttr(name))
                .Append("\">")
                .Append(XmlEscapeText(value))
                .Append("</w:Selector>");
        }

        return $"""
<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"
            xmlns:a="http://schemas.xmlsoap.org/ws/2004/08/addressing"
            xmlns:w="http://schemas.dmtf.org/wbem/wsman/1/wsman.xsd">
  <s:Header>
    <a:Action>http://schemas.xmlsoap.org/ws/2004/09/transfer/Get</a:Action>
    <a:To>{scheme}://{ip}:{port}/wsman</a:To>
    <w:ResourceURI>{XmlEscapeText(resourceUri)}</w:ResourceURI>
    <a:MessageID>uuid:{Guid.NewGuid()}</a:MessageID>
    <a:ReplyTo><a:Address>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</a:Address></a:ReplyTo>
    <w:OperationTimeout>PT30.000S</w:OperationTimeout>
    <w:SelectorSet>
      {selectorXml}
    </w:SelectorSet>
  </s:Header>
  <s:Body/>
</s:Envelope>
""";
    }

    private static string BuildEnumerateEnvelope(string ip, int port, bool useTls, string resourceUri)
    {
        var scheme = useTls ? "https" : "http";
        return $"""
<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"
            xmlns:a="http://schemas.xmlsoap.org/ws/2004/08/addressing"
            xmlns:w="http://schemas.dmtf.org/wbem/wsman/1/wsman.xsd"
            xmlns:n="http://schemas.xmlsoap.org/ws/2004/09/enumeration">
  <s:Header>
    <a:Action>http://schemas.xmlsoap.org/ws/2004/09/enumeration/Enumerate</a:Action>
    <a:To>{scheme}://{ip}:{port}/wsman</a:To>
    <w:ResourceURI>{XmlEscapeText(resourceUri)}</w:ResourceURI>
    <a:MessageID>uuid:{Guid.NewGuid()}</a:MessageID>
    <a:ReplyTo><a:Address>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</a:Address></a:ReplyTo>
    <w:OperationTimeout>PT30.000S</w:OperationTimeout>
  </s:Header>
  <s:Body>
    <n:Enumerate>
      <w:OptimizeEnumeration/>
      <w:MaxElements>200</w:MaxElements>
    </n:Enumerate>
  </s:Body>
</s:Envelope>
""";
    }

    private static string BuildPullEnvelope(string ip, int port, bool useTls, string resourceUri, string enumerationContext)
    {
        var scheme = useTls ? "https" : "http";
        return $"""
<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"
            xmlns:a="http://schemas.xmlsoap.org/ws/2004/08/addressing"
            xmlns:w="http://schemas.dmtf.org/wbem/wsman/1/wsman.xsd"
            xmlns:n="http://schemas.xmlsoap.org/ws/2004/09/enumeration">
  <s:Header>
    <a:Action>http://schemas.xmlsoap.org/ws/2004/09/enumeration/Pull</a:Action>
    <a:To>{scheme}://{ip}:{port}/wsman</a:To>
    <w:ResourceURI>{XmlEscapeText(resourceUri)}</w:ResourceURI>
    <a:MessageID>uuid:{Guid.NewGuid()}</a:MessageID>
    <a:ReplyTo><a:Address>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</a:Address></a:ReplyTo>
    <w:OperationTimeout>PT30.000S</w:OperationTimeout>
  </s:Header>
  <s:Body>
    <n:Pull>
      <n:EnumerationContext>{XmlEscapeText(enumerationContext)}</n:EnumerationContext>
      <w:MaxElements>200</w:MaxElements>
    </n:Pull>
  </s:Body>
</s:Envelope>
""";
    }

    private static bool IsSoapFault(XDocument doc)
        => doc.Descendants().Any(e => e.Name.LocalName == "Fault");

    private static bool HasEndOfSequence(XDocument doc)
        => doc.Descendants().Any(e => e.Name.LocalName == "EndOfSequence");

    private static string? FirstDescendantText(XDocument doc, string localName)
        => doc.Descendants().FirstOrDefault(e => e.Name.LocalName == localName)?.Value;

    private static IEnumerable<XElement> ExtractPullItems(XDocument doc)
    {
        var items = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Items");
        if (items == null)
        {
            yield break;
        }

        foreach (var child in items.Elements())
        {
            yield return child;
        }
    }

    private static string XmlEscapeText(string s)
        => s.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);

    private static string XmlEscapeAttr(string s)
        => XmlEscapeText(s).Replace("\"", "&quot;", StringComparison.Ordinal);

    private static string BuildIdentifyEnvelope()
    {
        return """
<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"
            xmlns:wsmid="http://schemas.dmtf.org/wbem/wsman/identity/1/wsmanidentity.xsd">
  <s:Header/>
  <s:Body>
    <wsmid:Identify/>
  </s:Body>
</s:Envelope>
""";
    }

    private IdentifyResult? ParseIdentifyResponse(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            var productVendor = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "ProductVendor")?.Value;
            var productVersion = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "ProductVersion")?.Value;
            var protocolVersion = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "ProtocolVersion")?.Value;

            if (string.IsNullOrWhiteSpace(productVendor) && string.IsNullOrWhiteSpace(productVersion))
            {
                return null;
            }

            return new IdentifyResult
            {
                ProductVendor = productVendor,
                ProductVersion = productVersion,
                ProtocolVersion = protocolVersion
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to parse identify response");
            return null;
        }
    }
}

public class IdentifyResult
{
    public string? ProductVendor { get; set; }
    public string? ProductVersion { get; set; }
    public string? ProtocolVersion { get; set; }
}
