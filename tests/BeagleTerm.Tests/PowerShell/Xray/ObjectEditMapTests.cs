using System.Management.Automation;
using BeagleTerm.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Xray;

/// <summary>
/// The write-back table: which cells are editable, and the exact command an edit becomes — identity read from the
/// object, every value a validated literal. Objects are built in memory (no runspace, no real service).
/// </summary>
public class ObjectEditMapTests
{
    private static PSObject Fake(string typeName, params (string Name, object? Value)[] props)
    {
        var o = new PSObject();
        o.TypeNames.Insert(0, typeName);
        foreach (var (name, value) in props) o.Properties.Add(new PSNoteProperty(name, value));
        return o;
    }

    private static PSObject Service(string name = "Spooler") => Fake("System.ServiceProcess.ServiceController",
        ("Name", name), ("DisplayName", "Print Spooler"), ("StartType", "Automatic"), ("Status", "Running"), ("Description", "d"));

    [Fact]
    public void A_service_start_type_is_edited_through_Set_Service_with_a_validated_enum()
    {
        var plan = ObjectEditMap.Plan(Service(), "StartType", "manual");

        Assert.True(plan.Editable);
        Assert.Equal("Set-Service -Name 'Spooler' -StartupType Manual", plan.Command);
    }

    [Fact]
    public void An_enum_value_outside_the_choices_is_refused()
    {
        var plan = ObjectEditMap.Plan(Service(), "StartType", "Manual; Remove-Item C:\\");

        Assert.False(plan.Editable);
        Assert.Contains("not one of", plan.Reason);
    }

    [Fact]
    public void Text_is_a_single_quoted_literal_with_every_kind_of_quote_doubled()
    {
        var plan = ObjectEditMap.Plan(Service("it's"), "DisplayName", "a'b\u2019c $(evil)");

        Assert.True(plan.Editable);
        Assert.Equal("Set-Service -Name 'it''s' -DisplayName 'a''b\u2019\u2019c $(evil)'", plan.Command);
    }

    [Fact]
    public void A_value_that_spans_lines_is_refused()
    {
        Assert.False(ObjectEditMap.Plan(Service(), "DisplayName", "a\nRemove-Item x").Editable);
    }

    [Fact]
    public void A_file_rename_uses_the_full_path_from_the_object_and_refuses_a_path()
    {
        var file = new PSObject(new FileInfo(Path.Combine(Path.GetTempPath(), "report.txt")));

        var plan = ObjectEditMap.Plan(file, "Name", "final.txt");
        Assert.True(plan.Editable);
        Assert.Equal($"Rename-Item -LiteralPath '{Path.Combine(Path.GetTempPath(), "report.txt")}' -NewName 'final.txt'", plan.Command);

        Assert.False(ObjectEditMap.Plan(file, "Name", "../x.txt").Editable);
        Assert.False(ObjectEditMap.Plan(file, "Name", "  ").Editable);
    }

    [Fact]
    public void Booleans_and_dates_become_literals()
    {
        var file = new PSObject(new FileInfo(Path.Combine(Path.GetTempPath(), "a.txt")));

        Assert.EndsWith("-Name IsReadOnly -Value $true", ObjectEditMap.Plan(file, "IsReadOnly", "True").Command);
        Assert.False(ObjectEditMap.Plan(file, "IsReadOnly", "maybe").Editable);
        Assert.EndsWith("-Name LastWriteTime -Value ([datetime]'2024-05-01T14:30:00')",
            ObjectEditMap.Plan(file, "LastWriteTime", "2024-05-01 14:30").Command);
    }

    [Fact]
    public void A_property_with_no_Set_command_is_not_editable()
    {
        var plan = ObjectEditMap.Plan(Service(), "MachineName", "x");
        Assert.False(plan.Editable);
        Assert.Contains("cannot be edited", plan.Reason);

        var process = new PSObject(System.Diagnostics.Process.GetCurrentProcess());
        Assert.Empty(ObjectEditMap.EditableFor(process));
    }

    [Fact]
    public void The_editable_cells_of_a_service_name_their_kinds_and_choices()
    {
        var cells = ObjectEditMap.EditableFor(Service());

        var startType = Assert.Single(cells, c => c.Property == "StartType");
        Assert.Equal("enum", startType.Kind);
        Assert.Contains("Disabled", startType.Values!);
        Assert.Contains(cells, c => c.Property == "DisplayName" && c.Kind == "string");
    }

    [Fact]
    public void A_deserialized_object_from_a_remote_session_maps_like_the_live_one()
    {
        var remote = Fake("Deserialized.System.ServiceProcess.ServiceController", ("Name", "WinRM"), ("StartType", "Manual"));

        Assert.Equal("Set-Service -Name 'WinRM' -StartupType Disabled", ObjectEditMap.Plan(remote, "StartType", "Disabled").Command);
    }

    [Fact]
    public void An_environment_variable_is_set_on_the_Env_drive()
    {
        var entry = new PSObject(new System.Collections.DictionaryEntry("MY_VAR", "old"));
        entry.Properties.Add(new PSNoteProperty("PSProvider", "Microsoft.PowerShell.Core\\Environment"));

        Assert.Equal("Set-Item -LiteralPath 'Env:MY_VAR' -Value 'new'", ObjectEditMap.Plan(entry, "Value", "new").Command);
    }

    [Fact]
    public void A_registry_value_is_set_by_its_current_type_and_PS_properties_are_not_editable()
    {
        var values = Fake("System.Management.Automation.PSCustomObject",
            ("Theme", "dark"), ("Count", 3),
            ("PSPath", "Microsoft.PowerShell.Core\\Registry::HKEY_CURRENT_USER\\Software\\App"),
            ("PSProvider", "Microsoft.PowerShell.Core\\Registry"));

        Assert.Equal("Set-ItemProperty -LiteralPath 'Microsoft.PowerShell.Core\\Registry::HKEY_CURRENT_USER\\Software\\App' -Name 'Count' -Value 7",
            ObjectEditMap.Plan(values, "Count", "7").Command);
        Assert.False(ObjectEditMap.Plan(values, "Count", "seven").Editable);
        Assert.False(ObjectEditMap.Plan(values, "PSPath", "x").Editable);
        Assert.DoesNotContain(ObjectEditMap.EditableFor(values), c => c.Property.StartsWith("PS"));
    }

    [Fact]
    public void A_plain_custom_object_is_not_editable()
    {
        var custom = Fake("System.Management.Automation.PSCustomObject", ("Name", "x"), ("Size", 3));
        Assert.Empty(ObjectEditMap.EditableFor(custom));
        Assert.False(ObjectEditMap.Plan(custom, "Name", "y").Editable);
    }

    [Fact]
    public void An_object_that_does_not_say_which_item_it_is_is_not_edited()
    {
        var nameless = Fake("System.ServiceProcess.ServiceController", ("Name", ""), ("StartType", "Manual"));
        Assert.False(ObjectEditMap.Plan(nameless, "StartType", "Disabled").Editable);
    }
}
