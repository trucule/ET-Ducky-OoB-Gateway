namespace ETDucky.Gateway.AmtClient;

/// <summary>Common Intel AMT / DMTF resource URIs for WS-Management inventory.</summary>
public static class AmtWsmanResources
{
    public const string AmtSetupAndConfigurationService =
        "http://intel.com/wbem/wscim/1/amt-schema/1/AMT_SetupAndConfigurationService";

    public const string AmtGeneralSettings =
        "http://intel.com/wbem/wscim/1/amt-schema/1/AMT_GeneralSettings";

    public const string CimComputerSystem =
        "http://schemas.dmtf.org/wbem/wscim/1/cim-schema/2/CIM_ComputerSystem";

    public const string CimChassis =
        "http://schemas.dmtf.org/wbem/wscim/1/cim-schema/2/CIM_Chassis";

    public const string CimProcessor =
        "http://schemas.dmtf.org/wbem/wscim/1/cim-schema/2/CIM_Processor";
}
