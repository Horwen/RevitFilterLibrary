using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace RevitFilterLibrary
{
    internal sealed partial class FilterCandidate
    {
        // Revit uses several built-in parameter IDs for the size displayed in Properties.
        private static readonly BuiltInParameter[] SizeFields =
        {
            BuiltInParameter.RBS_CALCULATED_SIZE,
            BuiltInParameter.RBS_PIPE_SIZE_FORMATTED_PARAM,
            BuiltInParameter.RBS_PIPE_CALCULATED_SIZE,
            BuiltInParameter.RBS_DUCT_CALCULATED_SIZE
        };
        private static readonly HashSet<ElementId> SizeFieldIds = new HashSet<ElementId>(SizeFields.Select(id => new ElementId(id)));

        private sealed class CategorySize
        {
            internal Category Category;
            internal ElementId ParameterId;
            internal Dictionary<object, Parameter> Values;
            internal bool Filterable;

            internal bool Matches(Element element, Document doc)
            {
                Parameter parameter = ReadSizeField(element, ParameterId);
                if (parameter == null) parameter = ReadSizeField(doc.GetElement(element.GetTypeId()), ParameterId);
                object value = parameter == null ? null : EqualityValue(parameter);
                string text = value as string;
                if (text != null)
                    return Values.Keys.OfType<string>().Contains(text, StringComparer.OrdinalIgnoreCase);
                return value != null && Values.ContainsKey(value);
            }
        }

        private static HashSet<ElementId> AddSizeCandidate(List<FilterCandidate> candidates, Document doc,
            IList<Element> selection, HashSet<ElementId> categories, ElementFilter categoryFilter)
        {
            var categorySizes = new Dictionary<ElementId, CategorySize>();
            foreach (var group in selection.GroupBy(e => e.Category.Id))
            {
                var sizes = group.Select(element => GetSizeFields(doc, element)).ToList();
                var allowed = new HashSet<ElementId>(ParameterFilterUtilities.GetFilterableParametersInCommon(doc, new[] { group.Key }));
                ElementId parameterId = sizes[0].Keys.Where(id => sizes.All(values => values.ContainsKey(id)))
                    .OrderByDescending(allowed.Contains).ThenByDescending(SizeFieldIds.Contains).FirstOrDefault();
                if (parameterId == null) return new HashSet<ElementId>();

                var distinct = new Dictionary<object, Parameter>();
                var strings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var fields in sizes)
                {
                    Parameter parameter = fields[parameterId];
                    object value = EqualityValue(parameter);
                    string text = value as string;
                    if (text != null && !strings.Add(text)) continue;
                    if (!distinct.ContainsKey(value)) distinct.Add(value, parameter);
                }
                categorySizes.Add(group.Key, new CategorySize
                {
                    Category = group.First().Category, ParameterId = parameterId, Values = distinct, Filterable = allowed.Contains(parameterId)
                });
            }

            bool canUseRules = categorySizes.Values.All(group => group.Filterable);
            var branches = new List<ElementFilter>();
            var lines = new List<string>();
            foreach (CategorySize group in categorySizes.Values.OrderBy(g => g.Category.Name))
            {
                var category = new[] { group.Category.Id };
                foreach (var value in group.Values)
                {
                    string label;
                    FilterRule equals = MakeEquality(doc, value.Value, value.Key, out label);
                    lines.Add(group.Category.Name + " · " + value.Value.Definition.Name + " = " + label);
                    if (canUseRules)
                    {
                        branches.Add(categories.Count == 1 ? new ElementParameterFilter(equals) :
                            new ElementParameterFilter(new FilterRule[] { new FilterCategoryRule(category), equals }));
                    }
                }
            }

            string details = "满足以下任一尺寸条件：" + Environment.NewLine + string.Join(Environment.NewLine, lines);
            if (canUseRules)
            {
                int previousCount = candidates.Count;
                ElementFilter rule = branches.Count == 1 ? branches[0] : new LogicalOrFilter(branches);
                AddCandidate(candidates, doc, selection, categories, categoryFilter, rule,
                    "尺寸（Size）· " + (branches.Count == 1 ? "单值" : branches.Count + " 项（或）"), details);
                if (candidates.Count > previousCount)
                {
                    var parameterIds = new HashSet<ElementId>(categorySizes.Values.Select(g => g.ParameterId));
                    return parameterIds.Count == 1 ? parameterIds : new HashSet<ElementId>();
                }
            }

            var matches = new FilteredElementCollector(doc).WhereElementIsNotElementType().WherePasses(categoryFilter)
                .Where(element =>
                {
                    CategorySize group;
                    return element.Category != null && categorySizes.TryGetValue(element.Category.Id, out group) && group.Matches(element, doc);
                })
                .Select(element => element.Id).ToList();
            var matchedIds = new HashSet<ElementId>(matches);
            if (selection.All(element => matchedIds.Contains(element.Id)))
            {
                candidates.Add(new FilterCandidate
                {
                    Description = "尺寸（Size）· 保存项目匹配结果（选择过滤器）",
                    Details = "Revit 的原生视图规则无法使用这些尺寸。此选项保存当前项目的匹配元素；新增构件或修改尺寸后请重新生成。" +
                        Environment.NewLine + details,
                    MatchCount = matches.Count,
                    SelectionIds = matches
                });
            }
            return new HashSet<ElementId>();
        }

        private static Dictionary<ElementId, Parameter> GetSizeFields(Document doc, Element element)
        {
            Element type = doc.GetElement(element.GetTypeId());
            var fields = new Dictionary<ElementId, Parameter>();
            foreach (Element source in new[] { element, type }.Where(source => source != null))
            {
                var known = SizeFields.Select(source.get_Parameter).Where(p => p != null);
                var named = source.Parameters.Cast<Parameter>().Where(p =>
                    p.Definition.Name == "尺寸" || string.Equals(p.Definition.Name, "Size", StringComparison.OrdinalIgnoreCase));
                foreach (Parameter parameter in known.Concat(named))
                {
                    if (!fields.ContainsKey(parameter.Id) && parameter.HasValue && EqualityValue(parameter) != null)
                        fields.Add(parameter.Id, parameter);
                }
            }
            return fields;
        }

        private static Parameter ReadSizeField(Element element, ElementId id)
        {
            if (element == null) return null;
            Parameter parameter = SizeFieldIds.Contains(id)
                ? element.get_Parameter((BuiltInParameter)id.Value)
                : element.Parameters.Cast<Parameter>().FirstOrDefault(p => p.Id == id && p.HasValue);
            return parameter != null && parameter.HasValue && EqualityValue(parameter) != null ? parameter : null;
        }
    }
}
