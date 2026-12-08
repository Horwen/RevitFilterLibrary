using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Forms = System.Windows.Forms;

namespace RevitFilterLibrary
{
    public class App : IExternalApplication
    {
        public Result OnStartup(UIControlledApplication app)
        {
            RibbonPanel panel = app.CreateRibbonPanel("过滤器库");
            panel.AddItem(new PushButtonData("FilterLibrary", "过滤器库", Assembly.GetExecutingAssembly().Location, typeof(ManageCommand).FullName)
            {
                ToolTip = "保存规则过滤器与视图图形设置，并在其他项目中导入。",
                Image = PluginIcon.Library.SmallImage,
                LargeImage = PluginIcon.Library.LargeImage
            });
            panel.AddItem(new PushButtonData("GenerateFilter", "从选择生成过滤器", Assembly.GetExecutingAssembly().Location, typeof(GenerateFilterCommand).FullName)
            {
                ToolTip = "启动后在模型中选取构件，完成选取即可预览条件并创建视图过滤器。",
                Image = PluginIcon.Generate.SmallImage,
                LargeImage = PluginIcon.Generate.LargeImage
            });
            UpdateClient.Start();
            return Result.Succeeded;
        }
        public Result OnShutdown(UIControlledApplication app) { return Result.Succeeded; }
    }

    [Transaction(TransactionMode.Manual)]
    public class ManageCommand : IExternalCommand
    {
        internal const string LibraryView = "FilterLibrary_Settings";
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            Document doc = data.Application.ActiveUIDocument == null ? null : data.Application.ActiveUIDocument.Document;
            if (doc == null || doc.IsFamilyDocument) { TaskDialog.Show("过滤器库", "请先打开一个项目文件。"); return Result.Cancelled; }
            try
            {
                using (ManagerForm form = new ManagerForm(doc))
                {
                    while (form.ShowDialog() == Forms.DialogResult.OK && form.EditMode)
                    {
                        Import(data.Application.Application, doc, form.PackagePath, false, true);
                        form.EditMode = false;
                        form.RefreshPackages();
                    }
                    if (form.DialogResult != Forms.DialogResult.OK) return Result.Cancelled;
                    if (form.SaveMode) Save(data.Application.Application, doc, form.SelectedIds, form.LibraryFolder, form.PackageName);
                    else Import(data.Application.Application, doc, form.PackagePath, form.ApplyToView, form.EditMode);
                }
                return Result.Succeeded;
            }
            catch (Exception ex) { message = ex.Message; TaskDialog.Show("过滤器库 — 未完成", ex.Message); return Result.Cancelled; }
        }

        static void Commit(Transaction t)
        {
            if (t.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Revit 未提交事务，本次更改已取消。");
        }

        static ElementId Copy(Document source, ElementId id, Document target, Type expected)
        {
            ICollection<ElementId> ids = ElementTransformUtils.CopyElements(source, new List<ElementId> { id }, target, Transform.Identity, new CopyPasteOptions());
            var candidates = ids.Where(x => expected.IsInstanceOfType(target.GetElement(x))).ToList();
            string name = source.GetElement(id).Name;
            ElementId result = candidates.FirstOrDefault(x => target.GetElement(x).Name == name);
            if (result == null && candidates.Count == 1) result = candidates[0];
            if (result == null) throw new InvalidOperationException("无法确定复制结果：" + name);
            return result;
        }

        static ElementId Pattern(Document source, ElementId id, Document target, Dictionary<long, ElementId> cache)
        {
            if (id == null || id.Value < 0) return id;
            ElementId mapped;
            if (cache.TryGetValue(id.Value, out mapped)) return mapped;
            Element element = source.GetElement(id);
            if (!(element is FillPatternElement) && !(element is LinePatternElement)) throw new InvalidOperationException("图形设置引用了无法读取的图案。");
            FillPatternElement fill = element as FillPatternElement;
            if (fill != null)
            {
                using (FillPattern definition = fill.GetFillPattern())
                {
                    if (definition.IsSolidFill)
                    {
                        FillPatternElement solid = new FilteredElementCollector(target).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().FirstOrDefault(x => x.GetFillPattern().IsSolidFill);
                        if (solid == null) throw new InvalidOperationException("目标项目中缺少实体填充图案。");
                        mapped = solid.Id;
                    }
                    else
                    {
                        string original = definition.Name;
                        int suffix = 1;
                        while (FillPatternElement.GetFillPatternElementByName(target, definition.Target, definition.Name) != null)
                            definition.Name = original + " [库 " + suffix++ + "]";
                        mapped = FillPatternElement.Create(target, definition).Id;
                    }
                }
            }
            else
            {
                using (LinePattern definition = ((LinePatternElement)element).GetLinePattern())
                {
                    string original = definition.Name;
                    int suffix = 1;
                    while (LinePatternElement.GetLinePatternElementByName(target, definition.Name) != null)
                        definition.Name = original + " [库 " + suffix++ + "]";
                    mapped = LinePatternElement.Create(target, definition).Id;
                }
            }
            cache[id.Value] = mapped;
            return mapped;
        }

        static OverrideGraphicSettings Graphics(Document source, Document target, OverrideGraphicSettings settings, Dictionary<long, ElementId> cache)
        {
            OverrideGraphicSettings result = new OverrideGraphicSettings(settings);
            result.SetProjectionLinePatternId(Pattern(source, settings.ProjectionLinePatternId, target, cache));
            result.SetCutLinePatternId(Pattern(source, settings.CutLinePatternId, target, cache));
            result.SetSurfaceForegroundPatternId(Pattern(source, settings.SurfaceForegroundPatternId, target, cache));
            result.SetSurfaceBackgroundPatternId(Pattern(source, settings.SurfaceBackgroundPatternId, target, cache));
            result.SetCutForegroundPatternId(Pattern(source, settings.CutForegroundPatternId, target, cache));
            result.SetCutBackgroundPatternId(Pattern(source, settings.CutBackgroundPatternId, target, cache));
            return result;
        }

        static void Save(Autodesk.Revit.ApplicationServices.Application app, Document source, List<ElementId> selected, string folder, string name)
        {
            if (selected.Count == 0) throw new InvalidOperationException("请至少勾选一个过滤器。");
            if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("请输入过滤器组名称。");
            Directory.CreateDirectory(folder);
            string file = LibrarySharing.ProjectFileName(name);
            List<string> matches = LibrarySharing.FindMatches(folder, file, name);
            ConflictAction action = matches.Count == 0 ? ConflictAction.KeepCopy :
                ManagerForm.ChooseConflict(matches.Select(Path.GetFileName).ToList(), matches.Count == 1);
            if (action == ConflictAction.Cancel) return;
            bool replace = action == ConflictAction.Replace;
            string path = replace ? matches[0] : LibrarySharing.AvailablePath(folder, file, matches.Count > 0);
            if (string.Equals(source.PathName, path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请关闭该库项目，再从其他项目保存覆盖。");
            string temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".rvt");
            string temporaryNote = temporary + LibrarySharing.MetadataSuffix;
            var changes = new LibraryFileChange(folder);
            Document library = null;
            int styled = 0;
            try
            {
                library = app.NewProjectDocument(UnitSystem.Metric);
                using (Transaction t = new Transaction(library, "保存过滤器库"))
                {
                    t.Start();
                    ViewFamilyType type = new FilteredElementCollector(library).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().First(x => x.ViewFamily == ViewFamily.ThreeDimensional);
                    View3D view = View3D.CreateIsometric(library, type.Id);
                    view.Name = LibraryView;
                    View active = source.ActiveView;
                    List<ElementId> applied = active.AreGraphicsOverridesAllowed() ? active.GetOrderedFilters().ToList() : new List<ElementId>();
                    List<ElementId> ordered = applied.Where(selected.Contains).Concat(selected.Where(x => !applied.Contains(x))).ToList();
                    Dictionary<long, ElementId> cache = new Dictionary<long, ElementId>();
                    foreach (ElementId id in ordered)
                    {
                        ElementId copied = Copy(source, id, library, typeof(ParameterFilterElement));
                        view.AddFilter(copied);
                        if (applied.Contains(id))
                        {
                            view.SetFilterOverrides(copied, Graphics(source, library, active.GetFilterOverrides(id), cache));
                            view.SetFilterVisibility(copied, active.GetFilterVisibility(id));
                            view.SetIsFilterEnabled(copied, active.GetIsFilterEnabled(id));
                            styled++;
                        }
                    }
                    Commit(t);
                }
                library.SaveAs(temporary, new SaveAsOptions { OverwriteExistingFile = false, MaximumBackups = 1 });
                library.Close(false); library = null;
                bool preserveDisplayName = !string.Equals(file, name + ".rvt", StringComparison.Ordinal) ||
                    (replace && !string.Equals(Path.GetFileName(path), file, StringComparison.Ordinal));
                if (preserveDisplayName) new XElement("FilterLibrary", new XElement("Name", name)).Save(temporaryNote);
                try { changes.Publish(temporary, preserveDisplayName ? temporaryNote : null, path, replace); }
                catch { changes.Rollback(); throw; }
            }
            finally
            {
                if (library != null) library.Close(false);
                if (File.Exists(temporary)) File.Delete(temporary);
                if (File.Exists(temporaryNote)) File.Delete(temporaryNote);
            }
            TaskDialog.Show("保存完成", "已保存 " + selected.Count + " 个过滤器，其中 " + styled + " 个包含当前视图图形设置。其余使用默认图形设置。\n\n" + path);
        }

        static void Import(Autodesk.Revit.ApplicationServices.Application app, Document target, string path, bool apply, bool edit)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) throw new InvalidOperationException("请选择有效的库文件。");
            if (string.Equals(target.PathName, path, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("不能将库文件导入其自身。");
            View active = target.ActiveView;
            if (!edit && apply && (!active.AreGraphicsOverridesAllowed() || active.ViewTemplateId != ElementId.InvalidElementId))
                throw new InvalidOperationException("当前视图不支持图形替换或已绑定视图样板。请取消“应用到当前视图”，或选择未绑定样板的模型视图。");
            Document library = null;
            int imported = 0;
            List<string> skipped = new List<string>();
            try
            {
                library = app.OpenDocumentFile(path);
                View view = new FilteredElementCollector(library).OfClass(typeof(View3D)).Cast<View>().FirstOrDefault(x => x.Name == LibraryView);
                if (view == null) throw new InvalidOperationException("该文件不是本插件创建的过滤器库。");
                List<ElementId> ids = view.GetOrderedFilters().ToList();
                var metadata = new LibraryMetadata(path);
                using (FilterPicker picker = new FilterPicker(library, ids, metadata, edit))
                {
                    if (picker.ShowDialog() != Forms.DialogResult.OK) return;
                    if (edit)
                    {
                        metadata.Save();
                        TaskDialog.Show("过滤器库", "已保存名称和注释。");
                        return;
                    }
                    ids = picker.SelectedIds;
                }
                if (ids.Count == 0) return;
                HashSet<string> existing = new HashSet<string>(new FilteredElementCollector(target).OfClass(typeof(FilterElement)).Cast<FilterElement>().Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
                var names = ids.ToDictionary(id => id, id => metadata.Name(library.GetElement(id)));
                var renamed = ids.Where(id => !existing.Contains(names[id]) && names[id] != library.GetElement(id).Name).ToList();
                if (renamed.Count > 0)
                {
                    // Avoid collisions with original names during copying. The carrier is closed without saving.
                    using (Transaction t = new Transaction(library, "准备导入过滤器"))
                    {
                        t.Start();
                        foreach (ElementId id in renamed) library.GetElement(id).Name = "FilterLibrary_" + Guid.NewGuid().ToString("N");
                        Commit(t);
                    }
                }
                using (Transaction t = new Transaction(target, "从过滤器库导入"))
                {
                    t.Start();
                    Dictionary<long, ElementId> cache = new Dictionary<long, ElementId>();
                    foreach (ElementId id in ids)
                    {
                        string filterName = names[id];
                        if (existing.Contains(filterName)) { skipped.Add(filterName); continue; }
                        ElementId copied = Copy(library, id, target, typeof(ParameterFilterElement));
                        Element copiedFilter = target.GetElement(copied);
                        if (copiedFilter.Name != filterName) copiedFilter.Name = filterName;
                        if (apply)
                        {
                            active.AddFilter(copied);
                            active.SetFilterOverrides(copied, Graphics(library, target, view.GetFilterOverrides(id), cache));
                            active.SetFilterVisibility(copied, view.GetFilterVisibility(id));
                            active.SetIsFilterEnabled(copied, view.GetIsFilterEnabled(id));
                        }
                        existing.Add(filterName); imported++;
                    }
                    Commit(t);
                }
            }
            finally { if (library != null) library.Close(false); }
            TaskDialog.Show("导入完成", "已导入 " + imported + " 个过滤器" + (apply ? "并应用到当前视图。" : "。可在视图过滤器设置中添加。") +
                (skipped.Count == 0 ? "" : "\n\n以下同名过滤器已跳过，保留项目现有设置：\n" + string.Join("\n", skipped)));
        }
    }

    internal sealed class LibraryMetadata
    {
        readonly string file;
        readonly XElement root;
        public string PackagePath { get; private set; }
        public bool ShowFileName { get; set; }

        public LibraryMetadata(string path)
        {
            PackagePath = path;
            file = path + LibrarySharing.MetadataSuffix;
            root = File.Exists(file) ? XElement.Load(file) : new XElement("FilterLibrary");
            if (root.Name != "FilterLibrary") throw new InvalidDataException("无法读取库注释：" + file);
        }

        XElement Entry(Element filter)
        {
            return filter == null ? root : root.Elements("Filter").FirstOrDefault(x => (string)x.Attribute("Id") == filter.UniqueId);
        }

        public string Name(Element filter)
        {
            XElement entry = Entry(filter);
            return (entry == null ? null : (string)entry.Element("Name")) ??
                (filter == null ? Path.GetFileNameWithoutExtension(PackagePath) : filter.Name);
        }

        public string Note(Element filter)
        {
            XElement entry = Entry(filter);
            return (entry == null ? null : (string)entry.Element("Note")) ?? "";
        }

        public void Update(Element filter, string name, string note)
        {
            XElement entry = Entry(filter);
            if (entry == null)
            {
                entry = new XElement("Filter", new XAttribute("Id", filter.UniqueId));
                root.Add(entry);
            }
            entry.SetElementValue("Name", name);
            entry.SetElementValue("Note", note);
        }

        public void Save()
        {
            string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                root.Save(temporary);
                if (File.Exists(file)) File.Replace(temporary, file, null);
                else File.Move(temporary, file);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        public override string ToString()
        {
            return ShowFileName ? Name(null) + "  [" + Path.GetFileName(PackagePath) + "]" : Name(null);
        }
    }

    internal class Item
    {
        public ElementId Id;
        public string Name;
        public override string ToString() { return Name; }
    }

    internal class FilterPicker : Forms.Form
    {
        readonly Forms.CheckedListBox list = new Forms.CheckedListBox { Dock = Forms.DockStyle.Fill, CheckOnClick = true };
        public List<ElementId> SelectedIds { get { return list.CheckedItems.Cast<Item>().Select(x => x.Id).ToList(); } }
        public FilterPicker(Document doc, IList<ElementId> ids, LibraryMetadata metadata, bool edit)
        {
            Icon = PluginIcon.Library.WindowIcon;
            Text = (edit ? "重命名和注释 · " : "选择要导入的过滤器 · ") + metadata.Name(null);
            Width = 560; Height = 520; StartPosition = Forms.FormStartPosition.CenterScreen;
            var entries = new Forms.ListBox { Dock = Forms.DockStyle.Fill };
            Forms.ListBox rows = edit ? entries : list;
            if (edit) entries.Items.Add(new Item { Name = "组 · " + metadata.Name(null) });
            foreach (ElementId id in ids)
            {
                var item = new Item { Id = id, Name = metadata.Name(doc.GetElement(id)) };
                if (edit) entries.Items.Add(item);
                else list.Items.Add(item, true);
            }
            var layout = new Forms.TableLayoutPanel { Dock = Forms.DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Forms.Padding(12) };
            layout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.Percent, 100));
            layout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.Absolute, 26));
            layout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.Absolute, 28));
            layout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.Absolute, 88));
            layout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.Absolute, 42));
            var name = new Forms.TextBox { Dock = Forms.DockStyle.Fill, ReadOnly = !edit, MaxLength = 255 };
            var note = new Forms.TextBox { Dock = Forms.DockStyle.Fill, ReadOnly = !edit, Multiline = true, ScrollBars = Forms.ScrollBars.Vertical };
            var actions = new Forms.FlowLayoutPanel { Dock = Forms.DockStyle.Fill, FlowDirection = Forms.FlowDirection.RightToLeft };
            var ok = new Forms.Button { Text = edit ? "保存更改" : "导入所选", AutoSize = true };
            var cancel = new Forms.Button { Text = "取消", AutoSize = true, DialogResult = Forms.DialogResult.Cancel };
            actions.Controls.Add(ok);
            actions.Controls.Add(cancel);

            // Keep drafts per row so switching rows does not discard edits.
            var drafts = new Dictionary<Item, KeyValuePair<string, string>>();
            Item previous = null;
            Func<Item, Element> filter = item => item.Id == null ? null : doc.GetElement(item.Id);
            Action remember = delegate
            {
                if (edit && previous != null) drafts[previous] = new KeyValuePair<string, string>(name.Text.Trim(), note.Text);
            };
            rows.SelectedIndexChanged += delegate
            {
                remember();
                previous = rows.SelectedItem as Item;
                if (previous == null) return;
                KeyValuePair<string, string> draft;
                if (!drafts.TryGetValue(previous, out draft))
                    draft = new KeyValuePair<string, string>(metadata.Name(filter(previous)), metadata.Note(filter(previous)));
                name.Text = draft.Key;
                note.Text = draft.Value;
            };
            ok.Click += delegate
            {
                if (edit)
                {
                    remember();
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (Item item in entries.Items)
                    {
                        Element element = filter(item);
                        KeyValuePair<string, string> draft;
                        bool edited = drafts.TryGetValue(item, out draft);
                        string candidate = edited ? draft.Key : metadata.Name(element);
                        if (candidate.Length == 0 || (element != null && (!NamingUtils.IsValidName(candidate) || !names.Add(candidate))))
                        {
                            Forms.MessageBox.Show(this, "请为每项填写有效名称。组内的过滤器名称必须唯一。\n\n" + item.Name, Text);
                            rows.SelectedItem = item;
                            return;
                        }
                    }
                    foreach (var draft in drafts)
                        metadata.Update(filter(draft.Key), draft.Value.Key, draft.Value.Value);
                }
                DialogResult = Forms.DialogResult.OK;
            };
            layout.Controls.Add(rows, 0, 0);
            layout.Controls.Add(new Forms.Label { Text = edit ? "名称和注释（选择上方条目进行编辑）" : "过滤器名称和注释", AutoSize = true }, 0, 1);
            layout.Controls.Add(name, 0, 2);
            layout.Controls.Add(note, 0, 3);
            layout.Controls.Add(actions, 0, 4);
            Controls.Add(layout);
            CancelButton = cancel;
            if (rows.Items.Count > 0) rows.SelectedIndex = 0;
        }
    }

    internal class ManagerForm : Forms.Form
    {
        readonly Forms.CheckedListBox filters = new Forms.CheckedListBox { Dock = Forms.DockStyle.Fill, CheckOnClick = true };
        readonly Forms.ListBox packages = new Forms.ListBox { Dock = Forms.DockStyle.Fill };
        readonly Forms.TextBox folder = new Forms.TextBox { Anchor = Forms.AnchorStyles.Left | Forms.AnchorStyles.Right, ReadOnly = true };
        readonly Forms.TextBox name = new Forms.TextBox { Dock = Forms.DockStyle.Fill, MaxLength = 255 };
        readonly Forms.CheckBox apply = new Forms.CheckBox { Text = "导入后应用到当前视图（含图形设置）", Checked = true, Dock = Forms.DockStyle.Fill };
        public bool SaveMode;
        public bool EditMode;
        public string LibraryFolder { get { return folder.Text; } }
        public string PackageName { get { return name.Text.Trim(); } }
        public string PackagePath
        {
            get
            {
                var package = packages.SelectedItem as LibraryMetadata;
                return package == null ? null : package.PackagePath;
            }
        }
        public bool ApplyToView { get { return apply.Checked; } }
        public List<ElementId> SelectedIds { get { return filters.CheckedItems.Cast<Item>().Select(x => x.Id).ToList(); } }
        public ManagerForm(Document doc)
        {
            Text = "Revit 2024 · 过滤器库"; Width = 840; Height = 640; MinimumSize = new System.Drawing.Size(680, 540);
            Icon = PluginIcon.Library.WindowIcon;
            StartPosition = Forms.FormStartPosition.CenterScreen; Font = new System.Drawing.Font("Microsoft YaHei UI", 10);
            AutoScaleMode = Forms.AutoScaleMode.Font;
            var root = new Forms.TableLayoutPanel { Dock = Forms.DockStyle.Fill, RowCount = 4, ColumnCount = 1, Padding = new Forms.Padding(14) };
            root.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            root.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.Percent, 100));
            root.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            root.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            var pathRow = new Forms.TableLayoutPanel { Dock = Forms.DockStyle.Fill, AutoSize = true, ColumnCount = 3, Margin = new Forms.Padding(0, 0, 0, 8) };
            pathRow.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.AutoSize));
            pathRow.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.Percent, 100));
            pathRow.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.AutoSize));
            folder.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RevitFilterLibrary", "2024", "Library");
            var browse = ActionButton("更改位置");
            browse.Click += delegate
            {
                using (var dialog = new Forms.FolderBrowserDialog { SelectedPath = folder.Text })
                {
                    if (dialog.ShowDialog(this) != Forms.DialogResult.OK) return;
                    folder.Text = dialog.SelectedPath;
                    folder.Select(0, 0);
                    RefreshPackages();
                }
            };
            pathRow.Controls.Add(new Forms.Label { Text = "库位置", AutoSize = true, Anchor = Forms.AnchorStyles.Left }, 0, 0);
            pathRow.Controls.Add(folder, 1, 0);
            pathRow.Controls.Add(browse, 2, 0);
            root.Controls.Add(pathRow, 0, 0);
            var tabs = new Forms.TabControl { Dock = Forms.DockStyle.Fill };
            var saveTab = new Forms.TabPage("从项目保存"); var importTab = new Forms.TabPage("管理过滤器库");
            var saveLayout = new Forms.TableLayoutPanel { Dock = Forms.DockStyle.Fill, RowCount = 3, ColumnCount = 1, Padding = new Forms.Padding(10) };
            saveLayout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            saveLayout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.Percent, 100));
            saveLayout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            saveLayout.Controls.Add(new Forms.Label { Text = "标有 [当前视图] 的过滤器同时保存该视图的图形设置。", AutoSize = true }, 0, 0);
            HashSet<ElementId> applied = new HashSet<ElementId>(doc.ActiveView.AreGraphicsOverridesAllowed() ? doc.ActiveView.GetFilters() : new List<ElementId>());
            foreach (ParameterFilterElement f in new FilteredElementCollector(doc).OfClass(typeof(ParameterFilterElement)).Cast<ParameterFilterElement>().OrderBy(x => x.Name))
                filters.Items.Add(new Item { Id = f.Id, Name = (applied.Contains(f.Id) ? "[当前视图] " : "") + f.Name }, false);
            saveLayout.Controls.Add(filters, 0, 1);
            var nameRow = new Forms.TableLayoutPanel { Dock = Forms.DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
            nameRow.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.AutoSize));
            nameRow.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.Percent, 100));
            nameRow.Controls.Add(new Forms.Label { Text = "组名称", AutoSize = true, Anchor = Forms.AnchorStyles.Left }, 0, 0);
            name.Text = "过滤器组_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
            nameRow.Controls.Add(name, 1, 0);
            saveLayout.Controls.Add(nameRow, 0, 2);
            saveTab.Controls.Add(saveLayout);
            var importLayout = new Forms.TableLayoutPanel { Dock = Forms.DockStyle.Fill, RowCount = 4, ColumnCount = 2, Padding = new Forms.Padding(10) };
            importLayout.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.Percent, 54));
            importLayout.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.Percent, 46));
            importLayout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            importLayout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            importLayout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.Percent, 100));
            importLayout.RowStyles.Add(new Forms.RowStyle(Forms.SizeType.AutoSize));
            var sharing = new Forms.FlowLayoutPanel { Dock = Forms.DockStyle.Fill, AutoSize = true };
            var receive = ActionButton("导入分享包…");
            var sendSelected = ActionButton("导出所选…");
            var sendAll = ActionButton("导出整个库…");
            receive.Click += delegate { ImportShared(); };
            sendSelected.Click += delegate { ExportShared(false); };
            sendAll.Click += delegate { ExportShared(true); };
            sharing.Controls.Add(receive);
            sharing.Controls.Add(sendSelected);
            sharing.Controls.Add(sendAll);
            importLayout.Controls.Add(sharing, 0, 0);
            importLayout.SetColumnSpan(sharing, 2);
            importLayout.Controls.Add(new Forms.Label { Text = "过滤器组", AutoSize = true }, 0, 1);
            importLayout.Controls.Add(new Forms.Label { Text = "组注释", AutoSize = true, Margin = new Forms.Padding(10, 3, 3, 3) }, 1, 1);
            packages.IntegralHeight = false;
            packages.HorizontalScrollbar = true;
            var groupNote = new Forms.TextBox
            {
                Dock = Forms.DockStyle.Fill,
                Multiline = true,
                WordWrap = true,
                ReadOnly = true,
                ScrollBars = Forms.ScrollBars.Vertical,
                MinimumSize = new System.Drawing.Size(0, Font.Height * 3 + 8),
                Margin = new Forms.Padding(10, 3, 3, 3)
            };
            var edit = ActionButton("重命名和注释");
            var remove = ActionButton("删除所选组…");
            var editActions = new Forms.FlowLayoutPanel { Dock = Forms.DockStyle.Fill, AutoSize = true, WrapContents = false };
            editActions.Controls.Add(edit);
            editActions.Controls.Add(remove);
            apply.Text = "同时应用到当前视图";
            apply.AutoSize = true;
            apply.Anchor = Forms.AnchorStyles.Left;
            editActions.Controls.Add(apply);
            var run = ActionButton("选择过滤器并导入项目…");
            Action updateSelection = delegate
            {
                var group = packages.SelectedItem as LibraryMetadata;
                string note = group == null ? "" : group.Note(null);
                groupNote.Text = note.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
                groupNote.Select(0, 0);
                groupNote.ScrollToCaret();
                edit.Enabled = remove.Enabled = apply.Enabled = sendSelected.Enabled = group != null;
                sendAll.Enabled = packages.Items.Count > 0;
                run.Enabled = tabs.SelectedTab == saveTab ? filters.CheckedItems.Count > 0 : group != null;
            };
            packages.SelectedIndexChanged += delegate { updateSelection(); };
            PackagesRefreshed += updateSelection;
            edit.Click += delegate { EditMode = true; DialogResult = Forms.DialogResult.OK; };
            remove.Click += delegate { DeleteSelected(doc.PathName); };
            importLayout.Controls.Add(packages, 0, 2);
            importLayout.Controls.Add(groupNote, 1, 2);
            importLayout.Controls.Add(editActions, 0, 3);
            importLayout.SetColumnSpan(editActions, 2);
            importTab.Controls.Add(importLayout);
            tabs.TabPages.Add(importTab); tabs.TabPages.Add(saveTab); root.Controls.Add(tabs, 0, 1);
            run.Anchor = Forms.AnchorStyles.Right;
            run.Margin = new Forms.Padding(3, 8, 3, 3);
            tabs.SelectedIndexChanged += delegate
            {
                run.Text = tabs.SelectedTab == saveTab ? "保存到库" : "选择过滤器并导入项目…";
                updateSelection();
            };
            filters.ItemCheck += delegate(object sender, Forms.ItemCheckEventArgs e)
            {
                if (tabs.SelectedTab == saveTab)
                    run.Enabled = e.NewValue == Forms.CheckState.Checked || filters.CheckedIndices.Cast<int>().Any(x => x != e.Index);
            };
            run.Click += delegate
            {
                SaveMode = tabs.SelectedTab == saveTab;
                if (SaveMode && SelectedIds.Count == 0) { Forms.MessageBox.Show("请勾选要保存的过滤器。"); return; }
                if (SaveMode && PackageName.Length == 0)
                {
                    Forms.MessageBox.Show(this, "请输入过滤器组名称。", "保存到库");
                    name.Focus();
                    return;
                }
                if (!SaveMode && PackagePath == null) { Forms.MessageBox.Show("请选择一个库文件。"); return; }
                DialogResult = Forms.DialogResult.OK;
            };
            root.Controls.Add(run, 0, 2);
            root.Controls.Add(CreateUpdateRow(), 0, 3);
            Controls.Add(root); RefreshPackages();
        }

        private Forms.Control CreateUpdateRow()
        {
            var row = new Forms.TableLayoutPanel { AutoSize = true, AutoSizeMode = Forms.AutoSizeMode.GrowAndShrink,
                Dock = Forms.DockStyle.Top, ColumnCount = 2 };
            row.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.Percent, 100));
            row.ColumnStyles.Add(new Forms.ColumnStyle(Forms.SizeType.AutoSize));
            var status = new Forms.Label { Anchor = Forms.AnchorStyles.Left | Forms.AnchorStyles.Right, AutoEllipsis = true,
                Height = Font.Height + 6 };
            var check = ActionButton("检查更新");
            string prefix = "当前版本 " + UpdateClient.Version;
            Action refresh = delegate
            {
                string message = UpdateClient.Status();
                status.Text = string.IsNullOrEmpty(message) ? prefix : prefix + " · " + message;
            };
            var timer = new Forms.Timer { Interval = 1000 };
            timer.Tick += delegate { refresh(); };
            VisibleChanged += delegate
            {
                if (Visible) { refresh(); timer.Start(); }
                else timer.Stop();
            };
            Disposed += delegate { timer.Dispose(); };
            check.Click += delegate
            {
                status.Text = prefix + (UpdateClient.Start() ? " · 已请求检查 GitHub 更新…" : " · 无法启动更新程序。");
            };
            refresh();
            row.Controls.Add(status, 0, 0);
            row.Controls.Add(check, 1, 0);
            return row;
        }
        static Forms.Button ActionButton(string label)
        {
            return new Forms.Button { Text = label, AutoSize = true, Padding = new Forms.Padding(8, 3, 8, 3) };
        }

        const string ShareFilter = "Revit 过滤器库分享包 (*.rflib)|*.rflib";

        internal static ConflictAction ChooseConflict(IList<string> matches, bool allowReplace)
        {
            var dialog = new TaskDialog("过滤器库同名冲突")
            {
                MainInstruction = "当前库已有同名过滤器组",
                MainContent = "覆盖会用新组替换原组。原组和注释可在库内回收站找回。",
                ExpandedContent = string.Join("\n", matches),
                CommonButtons = TaskDialogCommonButtons.Cancel,
                DefaultButton = TaskDialogResult.Cancel
            };
            dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "保留两份", "按编号保存新副本。");
            if (allowReplace) dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink2, "覆盖同名组");
            switch (dialog.Show())
            {
                case TaskDialogResult.CommandLink1: return ConflictAction.KeepCopy;
                case TaskDialogResult.CommandLink2: return ConflictAction.Replace;
                default: return ConflictAction.Cancel;
            }
        }

        void DeleteSelected(string activeProjectPath)
        {
            var group = packages.SelectedItem as LibraryMetadata;
            if (group == null) return;
            if (string.Equals(group.PackagePath, activeProjectPath, StringComparison.OrdinalIgnoreCase))
            {
                Forms.MessageBox.Show(this, "请先关闭该库项目。", "无法删除");
                return;
            }
            var answer = Forms.MessageBox.Show(this, "将「" + group.Name(null) + "」移到库内回收站？\n\n" +
                Path.GetFileName(group.PackagePath), "删除过滤器组", Forms.MessageBoxButtons.YesNo,
                Forms.MessageBoxIcon.Question, Forms.MessageBoxDefaultButton.Button2);
            if (answer != Forms.DialogResult.Yes) return;
            var changes = new LibraryFileChange(LibraryFolder);
            try
            {
                try { changes.RemoveGroup(group.PackagePath); }
                catch { changes.Rollback(); throw; }
                Forms.MessageBox.Show(this, "已移到库内回收站：\n" + changes.RecoveryFolder, "过滤器组已删除");
            }
            catch (Exception ex) { Forms.MessageBox.Show(this, ex.Message, "未能删除过滤器组"); }
            finally { RefreshPackages(); }
        }

        void ExportShared(bool all)
        {
            var paths = all ? packages.Items.Cast<LibraryMetadata>().Select(x => x.PackagePath).ToList() : new List<string> { PackagePath };
            if (paths.Count == 0 || paths[0] == null) return;
            using (var dialog = new Forms.SaveFileDialog
            {
                Filter = ShareFilter, DefaultExt = "rflib", AddExtension = true,
                FileName = all ? "Revit过滤器库.rflib" : Path.GetFileNameWithoutExtension(paths[0]) + ".rflib"
            })
            {
                if (dialog.ShowDialog(this) != Forms.DialogResult.OK) return;
                try
                {
                    LibrarySharing.Export(paths, dialog.FileName);
                    Forms.MessageBox.Show(this, "已导出 " + paths.Count + " 个过滤器组。\n\n" + dialog.FileName, "导出完成");
                }
                catch (Exception ex) { Forms.MessageBox.Show(this, ex.Message, "未能导出分享包"); }
            }
        }

        void ImportShared()
        {
            using (var dialog = new Forms.OpenFileDialog { Filter = ShareFilter })
            {
                if (dialog.ShowDialog(this) != Forms.DialogResult.OK) return;
                try
                {
                    List<string> added = LibrarySharing.Import(dialog.FileName, LibraryFolder, matches => ChooseConflict(matches, true));
                    if (added.Count == 0) return;
                    RefreshPackages(added[0]);
                    Forms.MessageBox.Show(this, "已将 " + added.Count + " 个过滤器组加入当前库。", "分享包导入完成");
                }
                catch (Exception ex) { Forms.MessageBox.Show(this, ex.Message, "未能导入分享包"); }
            }
        }

        event Action PackagesRefreshed;
        public void RefreshPackages(string selectedPath = null)
        {
            selectedPath = selectedPath ?? PackagePath;
            packages.Items.Clear();
            try
            {
                if (!Directory.Exists(folder.Text)) return;
                var groups = new List<LibraryMetadata>();
                foreach (string file in Directory.GetFiles(folder.Text, "*.rvt").OrderBy(x => x))
                {
                    try { groups.Add(new LibraryMetadata(file)); }
                    catch (Exception ex) { Forms.MessageBox.Show(this, file + "\n" + ex.Message, "无法读取该过滤器组"); }
                }
                var duplicates = new HashSet<string>(
                    groups.GroupBy(x => x.Name(null), StringComparer.OrdinalIgnoreCase)
                        .Where(x => x.Count() > 1).Select(x => x.Key), StringComparer.OrdinalIgnoreCase);
                foreach (LibraryMetadata group in groups)
                {
                    group.ShowFileName = duplicates.Contains(group.Name(null));
                    int index = packages.Items.Add(group);
                    if (string.Equals(group.PackagePath, selectedPath, StringComparison.OrdinalIgnoreCase))
                        packages.SelectedIndex = index;
                }
            }
            catch (Exception ex) { Forms.MessageBox.Show("无法读取库文件夹：" + ex.Message); }
            finally
            {
                if (packages.SelectedIndex < 0 && packages.Items.Count > 0) packages.SelectedIndex = 0;
                if (PackagesRefreshed != null) PackagesRefreshed();
            }
        }
    }
}
