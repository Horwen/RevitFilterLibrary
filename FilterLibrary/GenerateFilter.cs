using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using Forms = System.Windows.Forms;

namespace RevitFilterLibrary
{
    [Transaction(TransactionMode.Manual)]
    public class GenerateFilterCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            UIDocument uiDoc = data.Application.ActiveUIDocument;
            const string title = "从选择生成过滤器";
            if (uiDoc == null || uiDoc.Document.IsFamilyDocument)
            {
                TaskDialog.Show(title, "请先打开一个 Revit 项目。");
                return Result.Cancelled;
            }

            Document doc = uiDoc.Document;
            try
            {
                var picked = uiDoc.Selection.PickObjects(ObjectType.Element, "选取要分析的构件，选好后点击“完成”。");
                var selection = picked.Select(reference => reference.ElementId).Distinct().Select(doc.GetElement)
                    .Where(element => element != null && !(element is ElementType)).ToList();
                if (selection.Count == 0)
                {
                    TaskDialog.Show(title, "请至少选取一个构件实例。");
                    return Result.Cancelled;
                }

                View view = doc.ActiveView;
                bool canApply = view.AreGraphicsOverridesAllowed() &&
                    (view.ViewTemplateId == ElementId.InvalidElementId ||
                        ((View)doc.GetElement(view.ViewTemplateId)).GetNonControlledTemplateParameterIds()
                            .Contains(new ElementId(BuiltInParameter.VIS_GRAPHICS_FILTERS)));
                var categories = new HashSet<ElementId>(selection.Where(e => e.Category != null).Select(e => e.Category.Id));
                var candidates = FilterCandidate.Find(doc, selection, categories);
                var filters = new FilteredElementCollector(doc).OfClass(typeof(FilterElement))
                    .Cast<FilterElement>().OrderBy(f => f.Name).ToList();
                var names = new HashSet<string>(filters.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
                var appendTargets = filters.Where(f => f is SelectionFilterElement || f is ParameterFilterElement).ToList();
                string name = "选择生成的过滤器";
                for (int suffix = 2; names.Contains(name); suffix++) name = "选择生成的过滤器 " + suffix;

                using (var form = new GenerateFilterForm(candidates, selection.Count, name, names, canApply, appendTargets,
                    (chosen, target, useOr) => FilterEditPlan.Build(doc, selection, categories, chosen, target, useOr)))
                {
                    if (form.ShowDialog(new RevitDialogOwner(data.Application.MainWindowHandle)) != Forms.DialogResult.OK)
                        return Result.Cancelled;
                    using (var transaction = new Transaction(doc, title))
                    {
                        transaction.Start();
                        FilterElement filter = form.Plan.Save(doc, form.FilterName, form.Target);
                        if (form.ApplyToView && !view.GetFilters().Contains(filter.Id)) view.AddFilter(filter.Id);
                        if (transaction.Commit() != TransactionStatus.Committed)
                            throw new InvalidOperationException("Revit 未提交事务，本次创建已取消。");
                    }
                    TaskDialog.Show(title, (form.Target == null ? "已创建“" : "已更新“") + form.FilterName + "”。" +
                        (form.ApplyToView ? "\n过滤器已应用于当前视图，可在“可见性/图形替换 → 过滤器”设置显示效果。" : ""));
                }
                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                TaskDialog.Show(title + " — 未完成", ex.Message);
                return Result.Cancelled;
            }
        }
    }

    internal sealed class RevitDialogOwner : Forms.IWin32Window
    {
        internal RevitDialogOwner(IntPtr handle) { Handle = handle; }
        public IntPtr Handle { get; private set; }
    }

    internal sealed partial class FilterCandidate
    {
        // Revit compares double values in its internal units.
        private const double DoubleTolerance = 1e-9;
        private static readonly ElementId TypeParameter = new ElementId(BuiltInParameter.ELEM_TYPE_PARAM);
        private static readonly ElementId FamilyAndTypeParameter = new ElementId(BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM);

        internal string Description { get; private set; }
        internal string Details { get; private set; }
        internal ElementFilter Rule { get; private set; }
        internal int MatchCount { get; private set; }
        internal ICollection<ElementId> SelectionIds { get; private set; }

        internal static List<FilterCandidate> Find(Document doc, IList<Element> selection, HashSet<ElementId> categories)
        {
            var candidates = new List<FilterCandidate>();
            var filterableCategories = new HashSet<ElementId>(ParameterFilterUtilities.GetAllFilterableCategories());
            if (selection.All(e => e.Category != null) && categories.IsSubsetOf(filterableCategories))
            {
                var categoryFilter = new ElementMulticategoryFilter(categories);
                var common = new HashSet<ElementId>(ParameterFilterUtilities.GetFilterableParametersInCommon(doc, categories));
                string categoryNames = string.Join("、", selection.Select(e => e.Category.Name).Distinct().OrderBy(n => n));
                HashSet<ElementId> sizeIds = AddSizeCandidate(candidates, doc, selection, categories, categoryFilter);
                int beforeType = candidates.Count;
                var typeRule = BuildTypeRule(doc, selection, categories, common);
                if (typeRule != null)
                {
                    string types = string.Join(Environment.NewLine, selection
                        .Select(e => (ElementType)doc.GetElement(e.GetTypeId()))
                        .GroupBy(t => t.Id).Select(g => g.First())
                        .Select(t => t.FamilyName + " / " + t.Name).OrderBy(n => n));
                    AddCandidate(candidates, doc, selection, categories, categoryFilter, typeRule,
                        "匹配所选族与类型", "类别：" + categoryNames + Environment.NewLine +
                        "匹配以下任一族 / 类型：" + Environment.NewLine + types);
                }
                bool hasTypeCandidate = candidates.Count > beforeType;

                var typeParameters = selection.Select(e => e.GetTypeId()).Distinct()
                    .ToDictionary(id => id, id => ReadParameters(doc.GetElement(id), common));
                var parameters = new List<Dictionary<ElementId, Parameter>>(selection.Count);
                foreach (Element element in selection)
                {
                    var values = ReadParameters(element, common);
                    foreach (var parameter in typeParameters[element.GetTypeId()])
                    {
                        if (!values.ContainsKey(parameter.Key)) values.Add(parameter.Key, parameter.Value);
                    }
                    parameters.Add(values);
                }

                foreach (Parameter parameter in parameters[0].Values.OrderBy(p => p.Definition.Name))
                {
                    if (sizeIds.Contains(parameter.Id)) continue;
                    if (hasTypeCandidate &&
                        (parameter.Id == TypeParameter || parameter.Id == FamilyAndTypeParameter)) continue;

                    string description;
                    string conditions;
                    ElementFilter rule = BuildParameterRule(doc, parameter, parameters, out description, out conditions);
                    if (rule == null) continue;
                    AddCandidate(candidates, doc, selection, categories, categoryFilter, rule,
                        description, "类别：" + categoryNames + Environment.NewLine + conditions);
                }
            }

            var ordered = candidates.OrderBy(c => c.SelectionIds != null).ThenBy(c => c.MatchCount).ToList();
            ordered.Add(new FilterCandidate
            {
                Description = "保存当前选择（选择过滤器）",
                Details = "此过滤器记录所选构件的元素 ID。以后新建的同类构件不会自动加入此选择集。",
                MatchCount = selection.Count
            });
            return ordered;
        }

        private static void AddCandidate(List<FilterCandidate> candidates, Document doc, IList<Element> selection,
            HashSet<ElementId> categories, ElementFilter categoryFilter, ElementFilter rule, string description, string details)
        {
            if (!ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(doc, categories, rule) ||
                !ParameterFilterElement.AllRuleParametersApplicable(doc, categories, rule) ||
                !selection.All(e => rule.PassesFilter(e))) return;

            int count = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                .WherePasses(categoryFilter).WherePasses(rule).GetElementCount();
            if (count < selection.Count) return;
            candidates.Add(new FilterCandidate { Rule = rule, Description = description, Details = details, MatchCount = count });
        }

        private static ElementFilter BuildTypeRule(Document doc, IList<Element> selection, HashSet<ElementId> categories,
            HashSet<ElementId> common)
        {
            var branches = new List<ElementFilter>();
            foreach (var group in selection.GroupBy(e => e.Category.Id))
            {
                var category = new[] { group.Key };
                var allowed = categories.Count == 1
                    ? common
                    : new HashSet<ElementId>(ParameterFilterUtilities.GetFilterableParametersInCommon(doc, category));

                foreach (var typeGroup in group.GroupBy(e => e.GetTypeId()))
                {
                    if (!(doc.GetElement(typeGroup.Key) is ElementType)) return null;
                    ElementFilter branch = null;
                    foreach (ElementId parameter in new[] { TypeParameter, FamilyAndTypeParameter }.Where(allowed.Contains))
                    {
                        var equals = ParameterFilterRuleFactory.CreateEqualsRule(parameter, typeGroup.Key);
                        var matchType = new ElementParameterFilter(equals);
                        if (!typeGroup.All(e => matchType.PassesFilter(e))) continue;

                        branch = categories.Count == 1 ? matchType :
                            new ElementParameterFilter(new FilterRule[] { new FilterCategoryRule(category), equals });
                        break;
                    }
                    if (branch == null) return null;
                    branches.Add(branch);
                }
            }
            return branches.Count == 1 ? branches[0] : new LogicalOrFilter(branches);
        }

        private static Dictionary<ElementId, Parameter> ReadParameters(Element element, HashSet<ElementId> filterable)
        {
            return element == null
                ? new Dictionary<ElementId, Parameter>()
                : element.Parameters.Cast<Parameter>().Where(p => filterable.Contains(p.Id) && p.HasValue)
                    .GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First());
        }

        private static ElementFilter BuildParameterRule(Document doc, Parameter sample,
            IList<Dictionary<ElementId, Parameter>> parameters, out string description, out string conditions)
        {
            description = conditions = null;
            var distinct = new Dictionary<object, Parameter>();
            var textValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var values in parameters)
            {
                Parameter parameter;
                if (!values.TryGetValue(sample.Id, out parameter)) return null;

                object value = EqualityValue(parameter);
                if (value == null) return null;
                string text = value as string;
                if (text != null && !textValues.Add(text)) continue;
                if (!distinct.ContainsKey(value)) distinct.Add(value, parameter);
            }

            var branches = new List<ElementFilter>(distinct.Count);
            var labels = new Dictionary<object, string>();
            foreach (var value in distinct)
            {
                string label;
                FilterRule rule = MakeEquality(doc, value.Value, value.Key, out label);
                branches.Add(new ElementParameterFilter(rule));
                labels.Add(value.Key, label);
            }

            string name = sample.Definition.Name;
            if (branches.Count == 1)
            {
                description = conditions = name + " = " + labels.Values.First();
                return branches[0];
            }

            // Distinguish exact values that Revit formats with the same display text.
            var repeatedLabels = new HashSet<string>(labels.Values.GroupBy(label => label).Where(g => g.Count() > 1).Select(g => g.Key));
            var lines = labels.Select(pair => name + " = " + (
                repeatedLabels.Contains(pair.Value) && pair.Key is double
                    ? pair.Value + "（内部值 " + ((double)pair.Key).ToString("G17") + "）"
                    : pair.Value));
            description = name + " 匹配 " + branches.Count + " 个值（或）";
            conditions = "满足以下任一条件：" + Environment.NewLine + string.Join(Environment.NewLine, lines);
            return new LogicalOrFilter(branches);
        }

        private static object EqualityValue(Parameter parameter)
        {
            switch (parameter.StorageType)
            {
                case StorageType.String:
                    string text = parameter.AsString();
                    return string.IsNullOrWhiteSpace(text) ? null : text;
                case StorageType.Integer:
                    return parameter.AsInteger();
                case StorageType.Double:
                    double number = parameter.AsDouble();
                    return double.IsInfinity(number) || double.IsNaN(number) ? null : (object)number;
                case StorageType.ElementId:
                    ElementId id = parameter.AsElementId();
                    return id == ElementId.InvalidElementId ? null : id;
                default:
                    return null;
            }
        }

        private static FilterRule MakeEquality(Document doc, Parameter parameter, object raw, out string label)
        {
            switch (parameter.StorageType)
            {
                case StorageType.String:
                    label = (string)raw;
                    return ParameterFilterRuleFactory.CreateEqualsRule(parameter.Id, label);
                case StorageType.Integer:
                    int integer = (int)raw;
                    label = parameter.AsValueString() ?? integer.ToString();
                    return ParameterFilterRuleFactory.CreateEqualsRule(parameter.Id, integer);
                case StorageType.Double:
                    double number = (double)raw;
                    label = parameter.AsValueString() ?? number.ToString("G17") + "（内部单位）";
                    return ParameterFilterRuleFactory.CreateEqualsRule(parameter.Id, number, DoubleTolerance);
                default:
                    ElementId id = (ElementId)raw;
                    Element reference = id.Value > 0 ? doc.GetElement(id) : null;
                    label = parameter.AsValueString() ?? (reference == null ? id.Value.ToString() : reference.Name);
                    return ParameterFilterRuleFactory.CreateEqualsRule(parameter.Id, id);
            }
        }
    }

    internal sealed class GenerateFilterForm : Forms.Form
    {
        private readonly Forms.DataGridView grid;
        private readonly Forms.TextBox name;
        private readonly Forms.CheckBox apply;
        private readonly Forms.ComboBox destination;
        private readonly IList<FilterElement> appendTargets;
        private readonly Forms.ToolTip toolTips = new Forms.ToolTip();

        internal FilterEditPlan Plan { get; private set; }
        internal FilterElement Target { get { return destination.SelectedIndex < 1 ? null : appendTargets[destination.SelectedIndex - 1]; } }
        internal string FilterName { get { return Target == null ? name.Text.Trim() : Target.Name; } }
        internal bool ApplyToView { get { return apply.Checked; } }

        internal GenerateFilterForm(IList<FilterCandidate> candidates, int selectedCount, string defaultName,
            HashSet<string> existingNames, bool canApply, IList<FilterElement> appendTargets,
            Func<IList<FilterCandidate>, FilterElement, bool, FilterEditPlan> build)
        {
            this.appendTargets = appendTargets;
            Text = "从选择生成过滤器";
            Icon = PluginIcon.Generate.WindowIcon;
            StartPosition = Forms.FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            AutoScaleMode = Forms.AutoScaleMode.Font;
            ClientSize = new Size(790, 620);
            MinimumSize = new Size(570, 440);

            var window = new Forms.TableLayoutPanel { Dock = Forms.DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
            window.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.Percent, 100));
            window.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.Percent, 100));
            var footerRow = new Forms.RowStyle(Forms.SizeType.Absolute, 86);
            window.RowStyles.Add(footerRow);
            Controls.Add(window);

            var viewport = new Forms.Panel { AutoScroll = true, Dock = Forms.DockStyle.Fill, Margin = Forms.Padding.Empty };
            window.Controls.Add(viewport, 0, 0);
            var layout = new Forms.TableLayoutPanel
            {
                Dock = Forms.DockStyle.Top, AutoSize = true, AutoSizeMode = Forms.AutoSizeMode.GrowAndShrink,
                Padding = new Forms.Padding(14, 12, 14, 6), ColumnCount = 1, RowCount = 6
            };
            layout.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.Percent, 100));
            layout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            var gridRow = new Forms.RowStyle(Forms.SizeType.Absolute, 210);
            var detailRow = new Forms.RowStyle(Forms.SizeType.Absolute, 86);
            layout.RowStyles.Add(gridRow);
            layout.RowStyles.Add(detailRow);
            layout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            layout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            layout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            viewport.Controls.Add(layout);

            string summary = "已选 " + selectedCount + " 个构件。逐条勾选要加入过滤器的条件。";
            if (candidates.Count == 1) summary += " 当前选择没有可用的参数规则或族类型组合。";
            var instructions = new Forms.Label { AutoSize = true, Text = summary, Margin = new Forms.Padding(3, 3, 3, 9) };
            layout.Controls.Add(instructions, 0, 0);

            grid = new Forms.DataGridView
            {
                Dock = Forms.DockStyle.Fill, MultiSelect = false, RowHeadersVisible = false,
                AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
                SelectionMode = Forms.DataGridViewSelectionMode.FullRowSelect, EditMode = Forms.DataGridViewEditMode.EditOnEnter,
                BackgroundColor = SystemColors.Window, AutoSizeColumnsMode = Forms.DataGridViewAutoSizeColumnsMode.Fill,
                ColumnHeadersHeightSizeMode = Forms.DataGridViewColumnHeadersHeightSizeMode.AutoSize,
                AutoSizeRowsMode = Forms.DataGridViewAutoSizeRowsMode.DisplayedCellsExceptHeaders,
                ColumnHeadersDefaultCellStyle = new Forms.DataGridViewCellStyle { WrapMode = Forms.DataGridViewTriState.False }
            };
            grid.Columns.Add(new Forms.DataGridViewCheckBoxColumn { HeaderText = "加入", AutoSizeMode = Forms.DataGridViewAutoSizeColumnMode.AllCells });
            grid.Columns.Add(new Forms.DataGridViewTextBoxColumn
            {
                HeaderText = "候选条件", ReadOnly = true,
                DefaultCellStyle = new Forms.DataGridViewCellStyle { WrapMode = Forms.DataGridViewTriState.True }
            });
            foreach (string heading in new[] { "项目匹配", "额外匹配" })
            {
                grid.Columns.Add(new Forms.DataGridViewTextBoxColumn
                {
                    HeaderText = heading, AutoSizeMode = Forms.DataGridViewAutoSizeColumnMode.DisplayedCells, ReadOnly = true,
                    DefaultCellStyle = new Forms.DataGridViewCellStyle { Alignment = Forms.DataGridViewContentAlignment.MiddleRight }
                });
            }
            foreach (Forms.DataGridViewColumn column in grid.Columns) column.SortMode = Forms.DataGridViewColumnSortMode.NotSortable;
            foreach (var candidate in candidates)
            {
                int row = grid.Rows.Add(false, candidate.Description, candidate.MatchCount, candidate.MatchCount - selectedCount);
                grid.Rows[row].Tag = candidate;
            }
            grid.Rows[0].Cells[0].Value = true;
            layout.Controls.Add(grid, 0, 1);

            var details = new Forms.TextBox
            {
                Dock = Forms.DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = Forms.ScrollBars.Vertical
            };
            grid.CurrentCellChanged += (sender, args) =>
            {
                var candidate = grid.CurrentRow == null ? null : grid.CurrentRow.Tag as FilterCandidate;
                details.Text = candidate == null ? "" : candidate.Details;
            };
            layout.Controls.Add(details, 0, 2);
            grid.CurrentCell = grid.Rows[0].Cells[1];
            details.Text = candidates[0].Details;

            var naming = new Forms.TableLayoutPanel { AutoSize = true, Dock = Forms.DockStyle.Top, ColumnCount = 2 };
            naming.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.AutoSize));
            naming.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.Percent, 100));
            naming.Controls.Add(new Forms.Label { Text = "保存到", AutoSize = true, Anchor = Forms.AnchorStyles.Left }, 0, 0);
            destination = new Forms.ComboBox { Dock = Forms.DockStyle.Fill, DropDownStyle = Forms.ComboBoxStyle.DropDownList };
            destination.Items.Add("新建过滤器");
            foreach (FilterElement filter in appendTargets)
                destination.Items.Add("追加到 " + filter.Name + (filter is SelectionFilterElement ? "（选择过滤器）" : ""));
            destination.SelectedIndex = 0;
            naming.Controls.Add(destination, 1, 0);
            naming.Controls.Add(new Forms.Label { Text = "过滤器名称", AutoSize = true, Anchor = Forms.AnchorStyles.Left }, 0, 1);
            name = new Forms.TextBox { Text = defaultName, Dock = Forms.DockStyle.Fill };
            naming.Controls.Add(name, 1, 1);
            naming.Controls.Add(new Forms.Label { Text = "合并方式", AutoSize = true, Anchor = Forms.AnchorStyles.Left }, 0, 2);
            var operation = new Forms.ComboBox { Dock = Forms.DockStyle.Fill, DropDownStyle = Forms.ComboBoxStyle.DropDownList };
            operation.Items.AddRange(new object[] { "或 · 满足任一条件", "且 · 满足全部条件" });
            operation.SelectedIndex = 0;
            naming.Controls.Add(operation, 1, 2);
            layout.Controls.Add(naming, 0, 3);

            var appendNote = new Forms.Label
            {
                AutoSize = true,
                Text = "跨类别追加请用“或”。追加会更新使用该过滤器的所有视图。"
            };
            layout.Controls.Add(appendNote, 0, 4);

            apply = new Forms.CheckBox
            {
                AutoSize = true, Checked = canApply, Enabled = canApply,
                Text = canApply ? "应用到当前视图" : "当前视图或其样板限制了过滤器应用"
            };
            layout.Controls.Add(apply, 0, 5);

            var footer = new Forms.TableLayoutPanel
            {
                AutoSize = true, AutoSizeMode = Forms.AutoSizeMode.GrowAndShrink, Dock = Forms.DockStyle.Fill,
                ColumnCount = 1, Padding = new Forms.Padding(14, 5, 14, 10), Margin = Forms.Padding.Empty
            };
            footer.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.Percent, 100));
            footer.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            footer.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            window.Controls.Add(footer, 0, 1);
            var previewText = new Forms.TextBox
            {
                Dock = Forms.DockStyle.Top, Text = "可预览合并后的匹配数量。", Multiline = true, ReadOnly = true,
                BorderStyle = Forms.BorderStyle.None, ScrollBars = Forms.ScrollBars.Vertical,
                BackColor = SystemColors.Control, Height = Font.Height * 2 + 4, TabStop = false
            };
            footer.Controls.Add(previewText, 0, 0);

            var buttons = new Forms.FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = Forms.AutoSizeMode.GrowAndShrink,
                Dock = Forms.DockStyle.Top, FlowDirection = Forms.FlowDirection.RightToLeft
            };
            var cancel = new Forms.Button { Text = "取消", AutoSize = true, DialogResult = Forms.DialogResult.Cancel };
            var create = new Forms.Button { Text = "创建过滤器", AutoSize = true };
            var preview = new Forms.Button { Text = "预览合并结果", AutoSize = true };
            Action refreshPreview = () =>
            {
                try
                {
                    var chosen = grid.Rows.Cast<Forms.DataGridViewRow>()
                        .Where(row => Equals(row.Cells[0].Value, true)).Select(row => (FilterCandidate)row.Tag).ToList();
                    Plan = build(chosen, Target, operation.SelectedIndex == 0);
                    previewText.Text = "合并后匹配 " + Plan.MatchCount + " 个，其中包含本次所选的 " + Plan.SelectedMatches + " / " + selectedCount + " 个。";
                }
                catch (Exception ex)
                {
                    Plan = null;
                    previewText.Text = ex.Message;
                }
            };
            grid.CurrentCellDirtyStateChanged += (sender, args) =>
            {
                if (grid.IsCurrentCellDirty) grid.CommitEdit(Forms.DataGridViewDataErrorContexts.Commit);
            };
            grid.CellValueChanged += (sender, args) => previewText.Text = "条件已更改，可重新预览。";
            operation.SelectedIndexChanged += (sender, args) => previewText.Text = "合并方式已更改，可重新预览。";
            destination.SelectedIndexChanged += (sender, args) =>
            {
                name.ReadOnly = Target != null;
                name.Text = Target == null ? name.Tag as string ?? defaultName : Target.Name;
                toolTips.SetToolTip(destination, destination.Text);
                create.Text = Target == null ? "创建过滤器" : "追加条件";
                previewText.Text = "目标已更改，可重新预览。";
            };
            name.TextChanged += (sender, args) => { if (Target == null) name.Tag = name.Text; };
            destination.DropDown += (sender, args) =>
            {
                int required = destination.Items.Cast<string>().Max(item => Forms.TextRenderer.MeasureText(item, destination.Font).Width);
                destination.DropDownWidth = Math.Max(destination.Width, Math.Min(
                    required + Forms.SystemInformation.VerticalScrollBarWidth * 2, Forms.Screen.FromControl(this).WorkingArea.Width - 24));
            };
            preview.Click += (sender, args) => refreshPreview();
            create.Click += (sender, args) =>
            {
                if (Target == null && (FilterName.Length == 0 || existingNames.Contains(FilterName) || !NamingUtils.IsValidName(FilterName)))
                {
                    Forms.MessageBox.Show(this, "请输入有效且在项目中未使用的过滤器名称。", Text);
                    name.Focus();
                    return;
                }
                refreshPreview();
                if (Plan != null) DialogResult = Forms.DialogResult.OK;
            };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(create);
            buttons.Controls.Add(preview);
            footer.Controls.Add(buttons, 0, 1);
            AcceptButton = create;
            CancelButton = cancel;

            EventHandler reflow = (sender, args) =>
            {
                int wrapWidth = Math.Max(120, viewport.ClientSize.Width - layout.Padding.Horizontal - Forms.SystemInformation.VerticalScrollBarWidth - 8);
                instructions.MaximumSize = new Size(wrapWidth, 0);
                appendNote.MaximumSize = new Size(wrapWidth, 0);
                apply.MaximumSize = new Size(wrapWidth, 0);
                grid.Columns[0].MinimumWidth = Forms.TextRenderer.MeasureText(grid.Columns[0].HeaderText, grid.Font).Width + 22;
                detailRow.Height = Font.Height * 3 + 14;
                previewText.Height = Font.Height * 2 + 4;
                int buttonWidth = Math.Max(1, window.ClientSize.Width - footer.Padding.Horizontal - buttons.Margin.Horizontal);
                footerRow.Height = footer.Padding.Vertical + previewText.Height + previewText.Margin.Vertical +
                    buttons.GetPreferredSize(new Size(buttonWidth, 0)).Height + buttons.Margin.Vertical;
                int otherRows = layout.GetPreferredSize(new Size(viewport.ClientSize.Width, 0)).Height - (int)gridRow.Height;
                gridRow.Height = Math.Max(Font.Height * 5 + 24, viewport.ClientSize.Height - otherRows - 4);
            };
            window.SizeChanged += reflow;
            viewport.SizeChanged += reflow;
            FontChanged += reflow;
            Load += reflow;
        }

        protected override void OnLoad(EventArgs e)
        {
            var workArea = Forms.Screen.FromControl(this).WorkingArea;
            MinimumSize = new Size(Math.Min(MinimumSize.Width, workArea.Width), Math.Min(MinimumSize.Height, workArea.Height));
            Size = new Size(Math.Min(Width, workArea.Width), Math.Min(Height, workArea.Height));
            base.OnLoad(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) toolTips.Dispose();
            base.Dispose(disposing);
        }
    }
}
