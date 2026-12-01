using System;
using System.Collections.Generic;
using MediaColor = System.Windows.Media.Color;

namespace MSSQLTool
{
    /// <summary>
    /// One configurable colour: what it paints, in which group the settings page lists it, and
    /// which colour and switch state a profile gets until the user changes them.
    /// </summary>
    public sealed class ColorSettingDefinition
    {
        public ColorSettingDefinition(string id, string group, string label, string description,
            string defaultColor, bool disabledHidesFeature = false)
        {
            Id = id;
            Group = group;
            Label = label;
            Description = description;
            DefaultColor = defaultColor ?? string.Empty;
            DefaultEnabled = true;
            DisabledHidesFeature = disabledHidesFeature;
        }

        /// <summary>Stable key stored in the settings; never translated and never renamed.</summary>
        public string Id { get; }

        /// <summary>Group caption shown above the entry (translated through the localizer).</summary>
        public string Group { get; }

        public string Label { get; }
        public string Description { get; }

        /// <summary>"#RRGGBB", or empty when the built-in theme colour is the default.</summary>
        public string DefaultColor { get; }

        public bool DefaultEnabled { get; }

        /// <summary>
        /// True for the editor decorations: switching them off hides the highlight instead of
        /// falling back to a built-in colour.  Completion icon colours fall back instead.
        /// </summary>
        public bool DisabledHidesFeature { get; }
    }

    /// <summary>
    /// The colour entries offered on the Colors settings page and the defaults they ship with.
    /// Adding an entry here is enough for it to appear in the page and to be stored; the
    /// renderer that owns the colour reads it through <see cref="ColorSettingsRuntime"/>.
    /// </summary>
    public static class ColorSettingsCatalog
    {
        public const string RelatedHighlightId = "editor.relatedHighlight";
        public const string BraceMatchId = "editor.braceMatch";
        public const string CompletionMatchAccentId = "completion.matchAccent";
        public const string CompletionTableId = "completion.table";
        public const string CompletionViewId = "completion.view";
        public const string CompletionProcedureId = "completion.procedure";
        public const string CompletionFunctionId = "completion.function";
        public const string CompletionColumnId = "completion.column";
        public const string CompletionKeywordId = "completion.keyword";
        public const string CompletionBackgroundId = "completion.background";
        public const string CompletionForegroundId = "completion.foreground";
        public const string CompletionSelectionBackgroundId = "completion.selectionBackground";
        public const string CompletionSelectionTextId = "completion.selectionText";
        public const string CompletionBorderId = "completion.border";
        public const string CompletionDividerId = "completion.divider";
        public const string CompletionFocusId = "completion.focus";
        public const string CompletionDetailsBackgroundId = "completion.detailsBackground";
        public const string CompletionDetailsTextId = "completion.detailsText";
        public const string CompletionParametersBackgroundId = "completion.parametersBackground";
        public const string CompletionParametersTextId = "completion.parametersText";
        public const string CompletionFooterBackgroundId = "completion.footerBackground";
        public const string CompletionFooterTextId = "completion.footerText";
        public const string CompletionIconTextId = "completion.iconText";
        public const string CompletionTriggerId = "completion.trigger";
        public const string CompletionSelectedTriggerId = "completion.selectedTrigger";
        public const string CompletionDatabaseId = "completion.database";
        public const string CompletionServerId = "completion.server";
        public const string CompletionSchemaId = "completion.schema";
        public const string CompletionParameterId = "completion.parameter";
        public const string CompletionSnippetId = "completion.snippet";
        public const string CompletionJoinId = "completion.join";
        public const string CompletionOtherId = "completion.other";

        public const string EditorGroup = "SQL editor";
        public const string CompletionGroup = "Completion popup";

        private static readonly ColorSettingDefinition[] definitions =
        {
            new ColorSettingDefinition(RelatedHighlightId, EditorGroup,
                "Related token highlight",
                "Other occurrences of the identifier at the caret. Off: nothing is highlighted.",
                string.Empty, disabledHidesFeature: true),
            new ColorSettingDefinition(BraceMatchId, EditorGroup,
                "Matching parenthesis highlight",
                "The pair of parentheses around the caret. Off: the pair is not marked.",
                string.Empty, disabledHidesFeature: true),
            new ColorSettingDefinition(CompletionMatchAccentId, CompletionGroup,
                "Matched text",
                "The prefix that matched inside a suggestion. Off: the built-in accent is used.",
                "#0A5CB0"),
            new ColorSettingDefinition(CompletionTableId, CompletionGroup,
                "Table icon", "The circle drawn before a table name. Off: the built-in colour is used.",
                "#287EA6"),
            new ColorSettingDefinition(CompletionViewId, CompletionGroup,
                "View icon", "The circle drawn before a view name. Off: the built-in colour is used.",
                "#259173"),
            new ColorSettingDefinition(CompletionProcedureId, CompletionGroup,
                "Procedure icon", "The circle drawn before a stored procedure name. Off: the built-in colour is used.",
                "#7055AA"),
            new ColorSettingDefinition(CompletionFunctionId, CompletionGroup,
                "Function icon", "The circle drawn before a function name. Off: the built-in colour is used.",
                "#BE6C23"),
            new ColorSettingDefinition(CompletionColumnId, CompletionGroup,
                "Column icon", "The circle drawn before a column name. Off: the built-in colour is used.",
                "#3C8241"),
            new ColorSettingDefinition(CompletionKeywordId, CompletionGroup,
                "Keyword icon", "The circle drawn before a keyword. Off: the built-in colour is used.",
                "#555555"),
            new ColorSettingDefinition(CompletionBackgroundId, CompletionGroup, "Popup background", string.Empty, ""),
            new ColorSettingDefinition(CompletionForegroundId, CompletionGroup, "Popup text", string.Empty, ""),
            new ColorSettingDefinition(CompletionSelectionBackgroundId, CompletionGroup, "Selected background", string.Empty, ""),
            new ColorSettingDefinition(CompletionSelectionTextId, CompletionGroup, "Selected text", string.Empty, ""),
            new ColorSettingDefinition(CompletionBorderId, CompletionGroup, "Popup border", string.Empty, ""),
            new ColorSettingDefinition(CompletionDividerId, CompletionGroup, "Popup divider", string.Empty, ""),
            new ColorSettingDefinition(CompletionFocusId, CompletionGroup, "Focused row outline", string.Empty, ""),
            new ColorSettingDefinition(CompletionDetailsBackgroundId, CompletionGroup, "Details background", string.Empty, ""),
            new ColorSettingDefinition(CompletionDetailsTextId, CompletionGroup, "Details text", string.Empty, ""),
            new ColorSettingDefinition(CompletionParametersBackgroundId, CompletionGroup, "Parameters background", string.Empty, ""),
            new ColorSettingDefinition(CompletionParametersTextId, CompletionGroup, "Parameters text", string.Empty, ""),
            new ColorSettingDefinition(CompletionFooterBackgroundId, CompletionGroup, "Footer background", string.Empty, ""),
            new ColorSettingDefinition(CompletionFooterTextId, CompletionGroup, "Footer text", string.Empty, ""),
            new ColorSettingDefinition(CompletionIconTextId, CompletionGroup, "Icon glyph", string.Empty, "#FFFFFF"),
            new ColorSettingDefinition(CompletionTriggerId, CompletionGroup, "Trigger badge", string.Empty, "#EBA91C"),
            new ColorSettingDefinition(CompletionSelectedTriggerId, CompletionGroup, "Selected trigger badge", string.Empty, "#FFDA5C"),
            new ColorSettingDefinition(CompletionDatabaseId, CompletionGroup, "Database icon", string.Empty, "#266EBE"),
            new ColorSettingDefinition(CompletionServerId, CompletionGroup, "Server icon", string.Empty, "#4C6378"),
            new ColorSettingDefinition(CompletionSchemaId, CompletionGroup, "Schema icon", string.Empty, "#4B7D91"),
            new ColorSettingDefinition(CompletionParameterId, CompletionGroup, "Parameter icon", string.Empty, "#A55276"),
            new ColorSettingDefinition(CompletionSnippetId, CompletionGroup, "Snippet icon", string.Empty, "#B48914"),
            new ColorSettingDefinition(CompletionJoinId, CompletionGroup, "Join icon", string.Empty, "#008291"),
            new ColorSettingDefinition(CompletionOtherId, CompletionGroup, "Other icons", string.Empty, "#696969"),
        };

        /// <summary>Every entry, in the order the settings page shows them.</summary>
        public static IReadOnlyList<ColorSettingDefinition> All => definitions;

        public static ColorSettingDefinition Find(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            foreach (ColorSettingDefinition definition in definitions)
            {
                if (string.Equals(definition.Id, id, StringComparison.OrdinalIgnoreCase)) return definition;
            }
            return null;
        }

        /// <summary>Turns a stored or picked colour into "#RRGGBB"; anything unreadable becomes empty (default).</summary>
        public static string NormalizeColor(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;

            try
            {
                System.Drawing.Color parsed = System.Drawing.ColorTranslator.FromHtml(value.Trim());
                if (parsed.IsEmpty) return string.Empty;
                return string.Format("#{0:X2}{1:X2}{2:X2}", parsed.R, parsed.G, parsed.B);
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        /// <summary>Reads a stored colour for a renderer; false means "use the built-in default".</summary>
        public static bool TryParseColor(string value, out MediaColor color)
        {
            color = default(MediaColor);
            if (string.IsNullOrWhiteSpace(value)) return false;

            try
            {
                System.Drawing.Color parsed = System.Drawing.ColorTranslator.FromHtml(value.Trim());
                if (parsed.IsEmpty) return false;
                color = MediaColor.FromRgb(parsed.R, parsed.G, parsed.B);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static string ToHex(MediaColor color)
        {
            return string.Format("#{0:X2}{1:X2}{2:X2}", color.R, color.G, color.B);
        }
    }

    /// <summary>
    /// Read side of the colour settings for the renderers.  A missing or unreadable value behaves
    /// exactly like the pre-existing built-in colour, so an upgrade never changes the look.
    /// </summary>
    public static class ColorSettingsRuntime
    {
        /// <summary>Raised after the page saved new colours, so open editors repaint immediately.</summary>
        public static event EventHandler Changed;

        public static bool IsEnabled(string id)
        {
            ColorSettingDefinition definition = ColorSettingsCatalog.Find(id);
            if (definition == null) return true;

            SettingsManager.ColorSettingEntry entry = SettingsManager.GetColorSettings().Find(id);
            return entry == null ? definition.DefaultEnabled : entry.enabled;
        }

        /// <summary>The user's colour for this entry, when it is enabled and readable.</summary>
        public static bool TryGetCustomColor(string id, out MediaColor color)
        {
            color = default(MediaColor);
            if (!IsEnabled(id)) return false;

            SettingsManager.ColorSettingEntry entry = SettingsManager.GetColorSettings().Find(id);
            if (entry == null) return false;

            return ColorSettingsCatalog.TryParseColor(entry.color, out color);
        }

        /// <summary>The colour the entry stands for: the custom one, or its built-in default.</summary>
        public static string EffectiveColorHex(string id)
        {
            ColorSettingDefinition definition = ColorSettingsCatalog.Find(id);
            if (definition == null) return string.Empty;

            SettingsManager.ColorSettingEntry entry = SettingsManager.GetColorSettings().Find(id);
            if (entry != null && entry.enabled)
            {
                string normalized = ColorSettingsCatalog.NormalizeColor(entry.color);
                if (normalized.Length > 0) return normalized;
            }

            return definition.DefaultColor;
        }

        /// <summary>Invalidates nothing by itself; subscribers drop their memoised colours.</summary>
        internal static void NotifyChanged()
        {
            EventHandler handler = Changed;
            if (handler == null) return;

            try
            {
                handler(null, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                MSSQLToolPackage._logger?.Debug(ex, "A colour settings subscriber failed.");
            }
        }
    }
}
