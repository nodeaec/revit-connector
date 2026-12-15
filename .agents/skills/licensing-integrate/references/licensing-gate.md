# The license gate in a command — full walkthrough

Detail for [`SKILL.md`](../SKILL.md) §5. The complete code is below. The Sample Plugin's
[`HelloCommand.cs`](https://github.com/nodeaec/revit-sample-plugin/blob/main/src/SamplePlugin/Commands/HelloCommand.cs)
is an optional worked example with extra comments.

## Design rules

1. **Call `Gate.Validate` directly.** There is no wrapper class. The package
   compiles into the plugin's folder, so the call is always there to make.
2. **No `try/catch` around it.** `Gate.Validate` never throws: a missing lease,
   corrupt data, or an unexpected error all come back as `IsLicensed = false`.
   A catch would only add a path to get wrong. (A machine without the Hub
   simply has no lease and validates as not-licensed, `Reason = NoLease`.)
3. **`IsLicensed` is the only branch point.** `Reason` (`GateReason`) names the
   case for logs or UI tweaks, never for deciding whether the command runs.
   Never string-match the message: its wording may change between versions.
4. **Show the message as-is, in the user's language.** `gate.GetMessage(MessageLanguage.English)`
   or `MessageLanguage.Portuguese`; the sample follows Revit's UI language.
   It already names the one reason and the next step, so it is the whole dialog
   content — never add a generic list of causes.
5. **Never show or log `LicenseKey`.** It is the end user's secret.

## The command (complete code to adapt)

Replace `<your-product-slug>`, `MyPlugin` and `MyCommand` with the real values. Keep
`UserLanguage` and `ShowBlockedDialog` together in one shared helper class when several
commands are gated, so they cannot drift.

```csharp
using System.Globalization;
using System.Text;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using NodeAec.Licensing;

namespace MyPlugin.Commands;

[Transaction(TransactionMode.Manual)]
public class MyCommand : IExternalCommand
{
    /// <summary>Product slug registered on Node.aec; the one value to change.</summary>
    public const string ProductSlug = "<your-product-slug>";

    /// <summary>Title of the dialog shown when there is no valid license.</summary>
    private const string BlockedTitle = "My Plugin — License Required";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        // Gate.Validate reads and verifies the local lease; it never throws and
        // makes no network call. It must be the first statement of Execute.
        Snapshot gate = Gate.Validate(ProductSlug);
        if (!gate.IsLicensed)
        {
            ShowBlockedDialog(gate.GetMessage(UserLanguage(commandData)));
            return Result.Cancelled;
        }

        // ... your paid feature ...

        TaskDialog.Show("My Plugin", BuildLicenseBlock(gate));
        return Result.Succeeded;
    }

    /// <summary>
    /// Node.aec messages come in Portuguese and English: follow Revit's UI language.
    /// </summary>
    private static MessageLanguage UserLanguage(ExternalCommandData commandData) =>
        commandData.Application.Application.Language == LanguageType.Brazilian_Portuguese
            ? MessageLanguage.Portuguese
            : MessageLanguage.English;

    /// <summary>
    /// Shows the "not licensed" dialog: the gate's message as the whole content, plus a
    /// link that opens the Connector. Never add a list of possible causes around it.
    /// </summary>
    private static void ShowBlockedDialog(string reason)
    {
        var dialog = new TaskDialog(BlockedTitle)
        {
            MainInstruction = "My Plugin requires an active Node.aec license.",
            MainContent = reason,
            CommonButtons = TaskDialogCommonButtons.Close
        };

        // OpenConnector does nothing when the Connector is not installed, which is why
        // the dialog always comes first: the message itself tells the user to install it.
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Open Node.aec Connector...");

        if (dialog.Show() == TaskDialogResult.CommandLink1)
        {
            Gate.OpenConnector();
        }
    }

    /// <summary>
    /// Formats the license details for display. LicenseKey is left out on purpose: it is
    /// the end user's secret and must never be shown, logged or sent anywhere.
    /// </summary>
    private static string BuildLicenseBlock(Snapshot gate)
    {
        var block = new StringBuilder();
        block.AppendLine("License (as reported by Node.aec):");
        block.Append("  Product     : ").AppendLine(gate.ProductName ?? "(not reported)");
        block.Append("  Type        : ").AppendLine(gate.LicenseType ?? "(not reported)");
        // ExpiresAt is null for licenses without an end date.
        block.Append("  Valid until : ").AppendLine(
            gate.ExpiresAt is { } expiry
                ? expiry.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : "no end date (perpetual)");
        return block.ToString();
    }
}
```

`ShowBlockedDialog` builds a `TaskDialog` whose `MainContent` is the message,
adds `AddCommandLink(... "Open Node.aec Connector...")` calling
`Gate.OpenConnector()` only on click, and the command then returns
`Result.Cancelled`. There is no code path past the gate without a license.

`BuildLicenseBlock` shows `ProductName`, `LicenseType` and `ExpiresAt`
(`null` renders "no end date (perpetual)", never "expired"). It leaves the
license key out on purpose.

## `Snapshot` members

As of Lite 0.3.0; the current list is in the [licensing-lite README](https://github.com/nodeaec/licensing-lite#snapshot).


| Member | Use |
|---|---|
| `IsLicensed` | The only branch point |
| `Reason` | `GateReason` value naming the case; logs and UI tweaks only |
| `GetMessage(MessageLanguage)` | End-user text, Portuguese or English |
| `Message` | Same as `GetMessage(MessageLanguage.Portuguese)` |
| `ProductName`, `LicenseType`, `ExpiresAt` | Display only; `null` on failure |
| `LicenseKey` | The user's secret: never show or log it |

## Threading reminder

Call `Gate.Validate` once per `Execute`, at entry. It does disk I/O (lease read +
DPAPI) on every call but no network and no Revit API — never put it in a
per-element loop or a `DynamicUpdater`. Call `Gate.OpenConnector()` on the UI
thread right after your dialog. See the
[Partner Integration Guide §3 rules](../../../../docs/PARTNER_INTEGRATION.md#rules-for-calling-the-gate)
and [about `Gate.OpenConnector()`](../../../../docs/PARTNER_INTEGRATION.md#about-gateopenconnector).
