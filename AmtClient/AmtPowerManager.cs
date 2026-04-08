using System.Xml.Linq;
using ETDucky.Gateway.Models;

namespace ETDucky.Gateway.AmtClient;

public class AmtPowerManager
{
    private readonly WsManClient _wsManClient;

    public AmtPowerManager(WsManClient wsManClient)
    {
        _wsManClient = wsManClient;
    }

    public async Task<int?> GetPowerStateAsync(
        string ip,
        int port,
        bool useTls,
        AmtCredentialPayload credentials,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var soap = BuildGetPowerStateEnvelope(ip, port, useTls);
        var doc = await _wsManClient.InvokeSoapAsync(ip, port, useTls, soap, credentials, timeoutMs, cancellationToken);
        return ParseIntValue(doc, "PowerState");
    }

    public async Task<int?> RequestPowerStateChangeAsync(
        string ip,
        int port,
        bool useTls,
        AmtCredentialPayload credentials,
        int targetPowerState,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var soap = BuildRequestPowerStateChangeEnvelope(ip, port, useTls, targetPowerState);
        var doc = await _wsManClient.InvokeSoapAsync(ip, port, useTls, soap, credentials, timeoutMs, cancellationToken);
        return ParseIntValue(doc, "ReturnValue");
    }

    private static int? ParseIntValue(XDocument doc, string localName)
    {
        var value = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == localName)?.Value;
        return int.TryParse(value, out var parsed) ? parsed : null;
    }

    private static string BuildGetPowerStateEnvelope(string ip, int port, bool useTls)
    {
        var scheme = useTls ? "https" : "http";
        return $"""
<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"
            xmlns:a="http://schemas.xmlsoap.org/ws/2004/08/addressing"
            xmlns:w="http://schemas.dmtf.org/wbem/wsman/1/wsman.xsd">
  <s:Header>
    <a:Action>http://schemas.xmlsoap.org/ws/2004/09/transfer/Get</a:Action>
    <a:To>{scheme}://{ip}:{port}/wsman</a:To>
    <w:ResourceURI>http://schemas.dmtf.org/wbem/wscim/1/cim-schema/2/CIM_AssociatedPowerManagementService</w:ResourceURI>
    <a:MessageID>uuid:{Guid.NewGuid()}</a:MessageID>
    <a:ReplyTo><a:Address>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</a:Address></a:ReplyTo>
  </s:Header>
  <s:Body/>
</s:Envelope>
""";
    }

    private static string BuildRequestPowerStateChangeEnvelope(string ip, int port, bool useTls, int targetPowerState)
    {
        var scheme = useTls ? "https" : "http";
        return $"""
<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"
            xmlns:a="http://schemas.xmlsoap.org/ws/2004/08/addressing"
            xmlns:w="http://schemas.dmtf.org/wbem/wsman/1/wsman.xsd"
            xmlns:p="http://schemas.dmtf.org/wbem/wscim/1/cim-schema/2/CIM_PowerManagementService">
  <s:Header>
    <a:Action>http://schemas.dmtf.org/wbem/wscim/1/cim-schema/2/CIM_PowerManagementService/RequestPowerStateChange</a:Action>
    <a:To>{scheme}://{ip}:{port}/wsman</a:To>
    <w:ResourceURI>http://schemas.dmtf.org/wbem/wscim/1/cim-schema/2/CIM_PowerManagementService</w:ResourceURI>
    <a:MessageID>uuid:{Guid.NewGuid()}</a:MessageID>
    <a:ReplyTo><a:Address>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</a:Address></a:ReplyTo>
  </s:Header>
  <s:Body>
    <p:RequestPowerStateChange_INPUT>
      <p:PowerState>{targetPowerState}</p:PowerState>
    </p:RequestPowerStateChange_INPUT>
  </s:Body>
</s:Envelope>
""";
    }
}
