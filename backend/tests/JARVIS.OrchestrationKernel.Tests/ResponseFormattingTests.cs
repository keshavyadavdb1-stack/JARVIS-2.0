using System.Collections.Generic;
using System.Reflection;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// Unit tests for the six RT-01 response-formatting fixes in TurnOrchestrator.
///
/// ComposeCapabilityResponse is private static, so tests invoke it via reflection.
/// Each test creates the same anonymous payload shape the handler creates and
/// asserts the formatted string contains actual data values, not a generic fallback.
/// </summary>
public sealed class ResponseFormattingTests
{
    // ── Reflection helper ────────────────────────────────────────────────────

    private static readonly MethodInfo _compose = typeof(TurnOrchestrator)
        .GetMethod("ComposeCapabilityResponse",
            BindingFlags.NonPublic | BindingFlags.Static)!;

    private static string Compose(string intent, object? payload)
    {
        var result = CapabilityResult.Success(payload);
        return (string)_compose.Invoke(null, new object[] { intent, result })!;
    }

    private sealed record FileMetadata(string path, string type, DateTime modifiedUtc, long? size);

    [Fact]
    public void WakeWordSensitivityReplyDistinguishesSavedPreferenceFromDetector()
    {
        var reply = Compose("SetWakeWordSensitivity", new { sensitivity = 0.7 });
        Assert.Contains("Saved your wake-word sensitivity preference", reply);
        Assert.Contains("detector still uses its built-in sensitivity", reply);
    }

    [Fact]
    public void FillWebFormSaysWhetherAnythingWasTypedOnThePage()
    {
        Assert.Contains("Nothing was typed", Compose("FillWebForm", new { visibleFieldsFilled = false }));
        Assert.StartsWith("I filled the form", Compose("FillWebForm", new { visibleFieldsFilled = true }));
    }

    [Fact]
    public void ConfigLookupReportsValueAndMissingKey()
    {
        const string key = "Shell:StartMinimised";
        Assert.Equal($"{key} is set to true.", Compose("GetConfigValue", new { key, found = true, value = "true" }));
        Assert.Equal($"No configuration value is set for {key}.", Compose("GetConfigValue", new { key, found = false }));
    }

    [Fact]
    public void LocalSearchReportsMatchingFilenamesAndAnEmptyResult()
    {
        var payload = new { files = new[] { new { name = "cobaltfinch.txt" } }, memoryHits = Array.Empty<object>() };
        Assert.Equal("Found cobaltfinch.txt.", Compose("LocalSearch", payload));
        Assert.Equal("No local matches found.",
            Compose("LocalSearch", new { files = Array.Empty<object>(), memoryHits = Array.Empty<object>() }));
    }

    [Theory]
    [InlineData(true, "The file contents match the expected text.")]
    [InlineData(false, "The file contents do not match the expected text.")]
    public void VerifyContentReportsTheActualComparison(bool matched, string expected)
    {
        Assert.Equal(expected, Compose("Verify File Content", new { matched, actual = "fixture" }));
    }

    [Fact]
    public void FindUiElementReportsTheMatchingControl()
    {
        var reply = Compose("FindUiElement", new { elements = new[] { new { name = "QaCounter517" } } });
        Assert.Contains("1 matching UI element", reply);
        Assert.Contains("QaCounter517", reply);
        Assert.Equal("No matching UI elements found.", Compose("FindUiElement", new { elements = Array.Empty<object>() }));
    }

    [Fact]
    public void GetFileInfoFormatsAnInternalTypedPayload()
    {
        var modified = new DateTime(2026, 12, 8, 7, 30, 0, DateTimeKind.Utc);
        var text = Compose("GetFileInfo", new FileMetadata("fixtures/qaverify.txt", "file", modified, 33));
        Assert.Contains("qaverify.txt", text);
        Assert.Contains("33 bytes", text);
        Assert.Contains(modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), text);
    }

    // ── 1. GetCpuInfo ────────────────────────────────────────────────────────

    [Fact]
    public void GetCpuInfo_Returns_ActualPercentage()
    {
        var payload = new { cpuUsagePercent = 42.7 };
        var text = Compose("GetCpuInfo", payload);

        Assert.DoesNotContain("CPU info retrieved", text);
        Assert.DoesNotContain("response error", text);
        Assert.Contains("42", text);
        Assert.Contains("%", text);
    }

    [Fact]
    public void GetCpuInfo_NullPayload_ReturnsNotAvailable()
    {
        var text = Compose("GetCpuInfo", null);
        Assert.Contains("not available", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── 2. GetMemoryInfo ─────────────────────────────────────────────────────

    [Fact]
    public void GetMemoryInfo_Returns_ActualValues()
    {
        // 8192 MB = 8.0 GB used, 16384 MB = 16.0 GB total → 50%
        var payload = new { ramUsedMb = 8192L, ramTotalMb = 16384L };
        var text = Compose("GetMemoryInfo", payload);

        Assert.DoesNotContain("Memory info retrieved", text);
        Assert.DoesNotContain("response error", text);
        Assert.Contains("8", text);
        Assert.Contains("16", text);
        Assert.Contains("GB", text);
    }

    [Fact]
    public void GetMemoryInfo_NullPayload_ReturnsNotAvailable()
    {
        var text = Compose("GetMemoryInfo", null);
        Assert.Contains("not available", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── 3. CheckInternetConnection ────────────────────────────────────────────

    [Fact]
    public void CheckInternetConnection_Connected_ShowsHostAndLatency()
    {
        var payload = new { connected = true, method = "HTTP HEAD", testedHost = "8.8.8.8", latencyMs = 42L };
        var text = Compose("CheckInternetConnection", payload);

        Assert.DoesNotContain("Done.", text);
        Assert.DoesNotContain("response error", text);
        Assert.Contains("Connected", text);
        Assert.Contains("8.8.8.8", text);
        Assert.Contains("42", text);
    }

    [Fact]
    public void CheckInternetConnection_NotConnected_ShowsHostName()
    {
        var payload = new { connected = false, method = "HTTP HEAD", testedHost = "8.8.8.8", latencyMs = -1L };
        var text = Compose("CheckInternetConnection", payload);

        Assert.DoesNotContain("Done.", text);
        Assert.DoesNotContain("response error", text);
        Assert.Contains("Not connected", text);
        Assert.Contains("8.8.8.8", text);
    }

    [Fact]
    public void CheckInternetConnection_NullPayload_ReturnsNotAvailable()
    {
        var text = Compose("CheckInternetConnection", null);
        Assert.Contains("not available", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── 4. GetDiskInfo ────────────────────────────────────────────────────────

    [Fact]
    public void GetDiskInfo_Returns_DriveData()
    {
        // The handler stores List<DriveHealthInfo>, but we use anonymous objects here
        // because the formatter uses reflection on property names, not type identity.
        var drives = new List<object>
        {
            new { Name = "C:\\", TotalGb = 500.0, FreeGb = 120.5, UsedPercent = 75.9 }
        };
        var payload = new { drives = (object)drives };
        var text = Compose("GetDiskInfo", payload);

        Assert.DoesNotContain("Disk info retrieved", text);
        Assert.DoesNotContain("response error", text);
        Assert.Contains("C:\\", text);
        Assert.Contains("120", text);
        Assert.Contains("500", text);
    }

    [Fact]
    public void GetDiskInfo_NullPayload_ReturnsNotAvailable()
    {
        var text = Compose("GetDiskInfo", null);
        Assert.Contains("not available", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── 5. ListProcesses ──────────────────────────────────────────────────────

    [Fact]
    public void ListProcesses_Returns_CountAndTopProcess()
    {
        var processes = new List<object>
        {
            new { Pid = 1234, Name = "chrome", MemoryMb = 512.0, CpuTimeSeconds = 10.0 },
            new { Pid = 5678, Name = "notepad", MemoryMb = 32.0, CpuTimeSeconds = 1.0 }
        };
        var payload = new { processes = (object)processes, limit = 100 };
        var text = Compose("ListProcesses", payload);

        Assert.DoesNotContain("Process list retrieved", text);
        Assert.DoesNotContain("response error", text);
        Assert.Contains("2", text);
        Assert.Contains("chrome", text);
        Assert.Contains("512", text);
    }

    [Fact]
    public void ListProcesses_NullPayload_ReturnsNotAvailable()
    {
        var text = Compose("ListProcesses", null);
        Assert.Contains("not available", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── 6. GetNetworkInfo ─────────────────────────────────────────────────────

    // Helper: build a minimal adapter object using the same property names
    // as NetworkAdapterInfo (reflection-based, so type identity doesn't matter).
    private static object MakeAdapter(
        string name, string desc, string type, string status,
        List<string>? ips = null) =>
        new {
            Name = name, Description = desc, Type = type,
            Status = status, Speed = 1000L, MacAddress = "",
            IpAddresses = ips ?? new List<string>()
        };

    // ── 6a. Physical-only scenarios ───────────────────────────────────────

    [Fact]
    public void GetNetworkInfo_SinglePhysicalEthernetUp_ShowsNameAndIp()
    {
        var adapters = new List<object> {
            MakeAdapter("Ethernet", "Realtek PCIe GbE", "Ethernet", "Up",
                new List<string> { "192.168.1.5", "fe80::1" })
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        // Should show name and routable IP, not link-local fe80
        Assert.Contains("Ethernet", text);
        Assert.Contains("192.168.1.5", text);
        Assert.DoesNotContain("response error", text);
        Assert.DoesNotContain("active adapter", text); // old misleading count phrase gone
    }

    [Fact]
    public void GetNetworkInfo_PhysicalWifiUp_ShowsNameAndIp()
    {
        var adapters = new List<object> {
            MakeAdapter("Wi-Fi", "Intel(R) Wi-Fi 6 AX201", "Wireless80211", "Up",
                new List<string> { "10.5.51.69", "fe80::1f6:1" })
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        Assert.Contains("Wi-Fi", text);
        Assert.Contains("10.5.51.69", text);
        Assert.DoesNotContain("virtual", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetNetworkInfo_PhysicalAdapterDown_ShowsDisconnected()
    {
        var adapters = new List<object> {
            MakeAdapter("Ethernet", "Realtek PCIe GbE", "Ethernet", "Down")
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        Assert.Contains("Ethernet", text);
        Assert.Contains("disconnected", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetNetworkInfo_PhysicalUpWithOnlyLinkLocalIp_FallsBackToLinkLocal()
    {
        // Up adapter with only a 169.254 APIPA address — still connected, show it
        var adapters = new List<object> {
            MakeAdapter("Ethernet", "Realtek PCIe GbE", "Ethernet", "Up",
                new List<string> { "169.254.1.2", "fe80::1" })
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        Assert.Contains("Ethernet", text);
        // Should fall back to showing the link-local address rather than blank
        Assert.DoesNotContain("connected, no IP", text);
    }

    // ── 6b. Virtual adapter scenarios ─────────────────────────────────────

    [Fact]
    public void GetNetworkInfo_WifiDirectStubs_CountedAsVirtualNotActive()
    {
        // Real machine shape: 2 Wi-Fi Direct stubs (Down) + 1 physical Wi-Fi (Up)
        var adapters = new List<object> {
            MakeAdapter("Local Area Connection* 1",  "Microsoft Wi-Fi Direct Virtual Adapter",   "Wireless80211", "Down"),
            MakeAdapter("Local Area Connection* 10", "Microsoft Wi-Fi Direct Virtual Adapter #2", "Wireless80211", "Down"),
            MakeAdapter("Wi-Fi", "Intel(R) Wi-Fi 6 AX201 160MHz", "Wireless80211", "Up",
                new List<string> { "10.5.51.69" })
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        // Physical section shows only the real Wi-Fi
        Assert.Contains("Wi-Fi", text);
        Assert.Contains("10.5.51.69", text);
        // Virtual stubs counted but not listed as active
        Assert.Contains("+2 virtual", text);
        // Must NOT say '3 active' or any equivalent
        Assert.DoesNotContain("3 active", text);
        Assert.DoesNotContain("active adapter", text);
    }

    [Fact]
    public void GetNetworkInfo_HyperVAdapter_CountedAsVirtual()
    {
        var adapters = new List<object> {
            MakeAdapter("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", "Ethernet", "Up",
                new List<string> { "172.19.0.1" })
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        Assert.Contains("+1 virtual", text);
        // Should NOT be listed in physical section
        Assert.DoesNotContain("172.19.0.1", text);
    }

    [Fact]
    public void GetNetworkInfo_WslAdapter_CountedAsVirtual()
    {
        var adapters = new List<object> {
            MakeAdapter("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter #2", "Ethernet", "Up",
                new List<string> { "172.26.0.1" })
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        Assert.Contains("+1 virtual", text);
        Assert.DoesNotContain("172.26.0.1", text);
    }

    [Fact]
    public void GetNetworkInfo_WanMiniport_CountedAsVirtual()
    {
        var adapters = new List<object> {
            MakeAdapter("Local Area Connection* 7", "WAN Miniport (IP)", "Ethernet", "Up")
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        // No physical adapters, 1 virtual
        Assert.Contains("No physical", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("+1 virtual", text);
    }

    // ── 6c. Tunnel / VPN scenarios ─────────────────────────────────────────

    [Fact]
    public void GetNetworkInfo_TunnelType_CountedAsTunnel()
    {
        var adapters = new List<object> {
            MakeAdapter("Teredo Tunneling Pseudo-Interface", "Teredo Tunneling Pseudo-Interface", "Tunnel", "Down")
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        Assert.Contains("+1 tunnel", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetNetworkInfo_PppType_CountedAsTunnel()
    {
        var adapters = new List<object> {
            MakeAdapter("Local Area Connection* 6", "WAN Miniport (PPPOE)", "Ppp", "Down")
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        Assert.Contains("+1 tunnel", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetNetworkInfo_WireGuardAdapter_CountedAsTunnel()
    {
        var adapters = new List<object> {
            MakeAdapter("WireGuard Tunnel", "WireGuard Tunnel", "Unknown", "Up")
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        Assert.Contains("+1 tunnel", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── 6d. Mixed real-machine-like scenarios ──────────────────────────────

    [Fact]
    public void GetNetworkInfo_MixedPhysicalAndVirtual_PhysicalListedVirtualCounted()
    {
        // Simulates the machine's actual shape: 1 physical Wi-Fi up,
        // 2 Wi-Fi Direct virtual stubs down, 1 physical Ethernet down
        var adapters = new List<object> {
            MakeAdapter("Local Area Connection* 1",  "Microsoft Wi-Fi Direct Virtual Adapter",   "Wireless80211", "Down"),
            MakeAdapter("Local Area Connection* 10", "Microsoft Wi-Fi Direct Virtual Adapter #2", "Wireless80211", "Down"),
            MakeAdapter("Wi-Fi", "Intel(R) Wi-Fi 6 AX201 160MHz", "Wireless80211", "Up",
                new List<string> { "10.5.51.69" }),
            MakeAdapter("Ethernet", "Realtek PCIe GbE Family Controller", "Ethernet", "Down")
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        Assert.Contains("Wi-Fi", text);
        Assert.Contains("10.5.51.69", text);
        Assert.Contains("Ethernet", text);
        Assert.Contains("disconnected", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("+2 virtual", text);
        Assert.DoesNotContain("4 active", text);
        Assert.DoesNotContain("active adapter", text);
    }

    [Fact]
    public void GetNetworkInfo_AllVirtualNoPhysical_ReportsNoPhysical()
    {
        var adapters = new List<object> {
            MakeAdapter("vEthernet (WSL)",           "Hyper-V Virtual Ethernet Adapter", "Ethernet",    "Up"),
            MakeAdapter("vEthernet (Default Switch)","Hyper-V Virtual Ethernet Adapter", "Ethernet",    "Up"),
            MakeAdapter("Teredo",                    "Teredo Tunneling Pseudo-Interface", "Tunnel",      "Down")
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        Assert.Contains("No physical", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("+2 virtual", text);
        Assert.Contains("+1 tunnel", text, StringComparison.OrdinalIgnoreCase);
    }

    // ── 6e. Edge cases ─────────────────────────────────────────────────────

    [Fact]
    public void GetNetworkInfo_NullPayload_ReturnsNotAvailable()
    {
        var text = Compose("GetNetworkInfo", null);
        Assert.Contains("not available", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetNetworkInfo_EmptyAdapterList_ReportsNoAdapters()
    {
        var adapters = new List<object>();
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        Assert.Contains("No network adapters found", text, StringComparison.OrdinalIgnoreCase);
    }
    // ── 6f. NDIS filter and Bluetooth scenarios (RT-01 follow-up) ──────────

    [Fact]
    public void GetNetworkInfo_NdisWfpFilter_CountedAsVirtual()
    {
        // Windows NDIS lightweight filter adapters bound to physical adapters
        var adapters = new List<object> {
            MakeAdapter("Ethernet-WFP Native MAC Layer LightWeight Filter-0000",
                        "WFP Native MAC Layer LightWeight Filter", "Ethernet", "Down"),
            MakeAdapter("Ethernet-QoS Packet Scheduler-0000",
                        "QoS Packet Scheduler", "Ethernet", "Down"),
            MakeAdapter("Wi-Fi", "Intel(R) Wi-Fi 6 AX201 160MHz", "Wireless80211", "Up",
                new List<string> { "10.5.51.69" })
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        // Physical section: only real Wi-Fi
        Assert.Contains("Wi-Fi", text);
        Assert.Contains("10.5.51.69", text);
        // Filter adapters counted as virtual, not listed as physical
        Assert.Contains("+2 virtual", text);
        Assert.DoesNotContain("WFP", text);
        Assert.DoesNotContain("QoS", text);
    }

    [Fact]
    public void GetNetworkInfo_BluetoothPan_CountedAsVirtual()
    {
        // Bluetooth PAN reports as Ethernet type in .NET — must not appear as physical
        var adapters = new List<object> {
            MakeAdapter("Bluetooth Network Connection",
                        "Bluetooth Device (Personal Area Network)", "Ethernet", "Down"),
            MakeAdapter("Wi-Fi", "Intel(R) Wi-Fi 6 AX201 160MHz", "Wireless80211", "Up",
                new List<string> { "10.5.51.69" })
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        Assert.Contains("Wi-Fi", text);
        Assert.DoesNotContain("Bluetooth", text);
        Assert.Contains("+1 virtual", text);
    }

    [Fact]
    public void GetNetworkInfo_FullMachineShape_OnlyPhysicalAdaptersListed()
    {
        // Exact adapter set from the runtime failure (RT-01 follow-up)
        var adapters = new List<object> {
            MakeAdapter("Wi-Fi", "Intel(R) Wi-Fi 6 AX201 160MHz", "Wireless80211", "Up",
                new List<string> { "10.5.51.69" }),
            MakeAdapter("Ethernet", "Realtek PCIe GbE Family Controller", "Ethernet", "Down"),
            MakeAdapter("Ethernet-WFP Native MAC Layer LightWeight Filter-0000",
                        "WFP Native MAC Layer LightWeight Filter", "Ethernet", "Down"),
            MakeAdapter("Ethernet-QoS Packet Scheduler-0000",
                        "QoS Packet Scheduler", "Ethernet", "Down"),
            MakeAdapter("Ethernet-WFP 802.3 MAC Layer LightWeight Filter-0000",
                        "WFP 802.3 MAC Layer LightWeight Filter", "Ethernet", "Down"),
            MakeAdapter("Bluetooth Network Connection",
                        "Bluetooth Device (Personal Area Network)", "Ethernet", "Down"),
            MakeAdapter("Local Area Connection* 1", "Microsoft Wi-Fi Direct Virtual Adapter",
                        "Wireless80211", "Down"),
            MakeAdapter("Local Area Connection* 10", "Microsoft Wi-Fi Direct Virtual Adapter #2",
                        "Wireless80211", "Down")
        };
        var text = Compose("GetNetworkInfo", new { adapters = (object)adapters });
        // Physical: Wi-Fi (Up) and Ethernet (Down)
        Assert.Contains("Wi-Fi", text);
        Assert.Contains("10.5.51.69", text);
        Assert.Contains("Ethernet (disconnected)", text);
        // Filter/Bluetooth/Wi-Fi Direct all counted as virtual
        Assert.Contains("+6 virtual", text);
        // None of the raw filter names appear
        Assert.DoesNotContain("WFP", text);
        Assert.DoesNotContain("QoS", text);
        Assert.DoesNotContain("Bluetooth", text);
        Assert.DoesNotContain("Wi-Fi Direct", text);
    }

}
