using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace RevitFilterLibrary
{
    internal sealed class FilterEditPlan
    {
        private ElementFilter rule;
        private ICollection<ElementId> ids;
        private HashSet<ElementId> categories;
        internal int MatchCount { get; private set; }
        internal int SelectedMatches { get; private set; }

        internal static FilterEditPlan Build(Document doc, IList<Element> selection, HashSet<ElementId> categories,
            IList<FilterCandidate> chosen, FilterElement target, bool useOr)
        {
            if (chosen.Count == 0) throw new InvalidOperationException("请先勾选至少一条条件。");
            bool useRules = chosen[0].Rule != null;
            if (chosen.Any(candidate => (candidate.Rule != null) != useRules))
                throw new InvalidOperationException("请单独选择规则条件或选择集条件。");

            var plan = new FilterEditPlan();
            if (useRules)
            {
                if (target is SelectionFilterElement)
                    throw new InvalidOperationException("此目标是选择过滤器。请选择规则过滤器，或勾选选择集条件。");
                plan.categories = new HashSet<ElementId>(categories);
                var rules = chosen.Select(candidate => candidate.Rule).ToList();
                var existing = target as ParameterFilterElement;
                if (existing != null)
                {
                    ElementFilter oldRule = existing.GetElementFilter();
                    ICollection<ElementId> oldCategories = existing.GetCategories();
                    if (!categories.SetEquals(oldCategories))
                    {
                        if (!useOr) throw new InvalidOperationException("跨类别追加请使用“或”，以保留各类别原有的匹配范围。");
                        rules = rules.Select(rule => ScopeToCategories(rule, categories)).ToList();
                        rules.Insert(0, ScopeToCategories(oldRule, oldCategories));
                        plan.categories.UnionWith(oldCategories);
                    }
                    else if (oldRule != null) rules.Insert(0, oldRule);
                    else if (useOr)
                        throw new InvalidOperationException("目标已匹配这些类别的全部构件。请选择“且”以缩小范围。");
                }
                plan.rule = rules.Count == 1 ? rules[0] : useOr
                    ? (ElementFilter)new LogicalOrFilter(rules) : new LogicalAndFilter(rules);
                if (!ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(doc, plan.categories, plan.rule) ||
                    !ParameterFilterElement.AllRuleParametersApplicable(doc, plan.categories, plan.rule))
                    throw new InvalidOperationException("Revit 无法保存这组规则。请选择其他条件或合并方式。");

                var categoryFilter = new ElementMulticategoryFilter(plan.categories);
                plan.MatchCount = new FilteredElementCollector(doc).WhereElementIsNotElementType().WherePasses(categoryFilter)
                    .WherePasses(plan.rule).GetElementCount();
                plan.SelectedMatches = selection.Count(e => plan.rule.PassesFilter(e));
            }
            else
            {
                if (target is ParameterFilterElement)
                    throw new InvalidOperationException("此目标是规则过滤器。请选择规则条件，或改为追加到选择过滤器。");
                var current = selection.Select(element => element.Id).ToList();
                var sets = chosen.Select(candidate => candidate.SelectionIds ?? current).ToList();
                var existing = target as SelectionFilterElement;
                if (existing != null)
                {
                    sets.Insert(0, existing.GetElementIds().Where(id => doc.GetElement(id) != null).ToList());
                }
                var result = new HashSet<ElementId>(sets[0]);
                foreach (var set in sets.Skip(1))
                {
                    if (useOr) result.UnionWith(set);
                    else result.IntersectWith(set);
                }
                plan.ids = result;
                plan.MatchCount = result.Count;
                plan.SelectedMatches = current.Count(result.Contains);
            }
            return plan;
        }

        private static ElementFilter ScopeToCategories(ElementFilter source, ICollection<ElementId> categories)
        {
            if (source == null) return CategoryAlternatives(categories, null);
            if (source.Inverted)
                throw new InvalidOperationException("含整体反向条件的过滤器无法跨类别追加。");

            var and = source as LogicalAndFilter;
            if (and != null)
                return new LogicalAndFilter(and.GetFilters().Select(filter => ScopeToCategories(filter, categories)).ToList());
            var or = source as LogicalOrFilter;
            if (or != null)
                return new LogicalOrFilter(or.GetFilters().Select(filter => ScopeToCategories(filter, categories)).ToList());

            var parameters = (ElementParameterFilter)source;
            var originalRules = parameters.GetRules();
            var categoryRule = originalRules.OfType<FilterCategoryRule>().SingleOrDefault();
            var scopedCategories = categoryRule == null ? categories : categoryRule.GetCategories();
            var alternatives = originalRules.Where(rule => !(rule is FilterCategoryRule))
                .Select(rule => CategoryAlternatives(scopedCategories, rule)).ToList();
            if (alternatives.Count == 0) return CategoryAlternatives(scopedCategories, null);
            return alternatives.Count == 1 ? alternatives[0] : new LogicalAndFilter(alternatives);
        }

        private static ElementFilter CategoryAlternatives(ICollection<ElementId> categories, FilterRule rule)
        {
            return new LogicalOrFilter(categories.Select(id =>
            {
                var category = new FilterCategoryRule(new[] { id });
                return (ElementFilter)(rule == null ? new ElementParameterFilter(category) :
                    new ElementParameterFilter(new FilterRule[] { category, rule }));
            }).ToList());
        }

        internal FilterElement Save(Document doc, string name, FilterElement target)
        {
            if (rule != null)
            {
                var existing = target as ParameterFilterElement;
                if (existing == null) return ParameterFilterElement.Create(doc, name, categories, rule);
                if (!categories.SetEquals(existing.GetCategories())) existing.SetCategories(categories);
                existing.SetElementFilter(rule);
                return existing;
            }

            var saved = target as SelectionFilterElement ?? SelectionFilterElement.Create(doc, name);
            saved.SetElementIds(ids);
            return saved;
        }
    }
}
