using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Easel.Generator;

/// <summary>
/// Compiles one XAML additional file into a private <c>InitializeComponent</c> for its <c>x:Class</c>.
/// </summary>
/// <remarks>
/// Supported subset:
/// <list type="bullet">
/// <item>Easel visual types written unprefixed and resolved against the visual backend (the root owner derives
/// from <c>VisualElement</c>, <c>Easel.ResourceDictionary</c> or <c>Easel.Visuals.Window</c>); local types through
/// any <c>clr-namespace:</c> prefix such as <c>local:</c>. A legacy
/// <c>v:</c> prefix still means the visual namespaces. A <c>System.Windows.Forms</c> control is wrapped in
/// <c>NativeElement&lt;T&gt;</c>: layout and attached members write the wrapper, the rest write the control, and
/// one visual content root can be nested inside it.</item>
/// <item>Direct child controls added to <c>Controls</c>; visual children are added with <c>Add</c> (or the single
/// content property when the parent has one).</item>
/// <item>Property elements for scalar values, <c>Resources</c>, <c>Controls</c>, list properties and attached
/// properties written as <c>&lt;Grid.Row&gt;1&lt;/Grid.Row&gt;</c>.</item>
/// <item>String, numeric, boolean, enum, color, padding, thickness, size, point and time-span literals.</item>
/// <item><c>{Binding Path, Mode}</c>, <c>{StaticResource Key}</c> and <c>{DynamicResource Key}</c> on visual
/// properties and attached properties; binding arguments include <c>UpdateSourceTrigger</c>, <c>ConverterCulture</c>
/// and the validation flags.</item>
/// <item><c>DataTemplate</c>, <c>ControlTemplate</c> and <c>ItemsPanelTemplate</c> resources and property elements;
/// each instance receives its own <c>VisualNameScope</c>.</item>
/// <item>Visual styles with direct or wrapped <c>Setter</c> and <c>VisualTrigger</c> elements.</item>
/// </list>
/// Anything else is reported as a diagnostic and skipped; there is no runtime XAML parser to fall back to.
/// </remarks>
internal sealed class XamlCompiler
{
    private readonly SourceProductionContext _production;
    private readonly string _filePath;
    private readonly string? _text;
    private readonly Compilation _compilation;
    private readonly bool _nullableAware;

    private readonly CodeBuilder _initialize = new();
    private readonly CodeBuilder _helpers = new();
    private readonly CodeBuilder _compiledHelpers = new();
    private readonly CodeBuilder _fields = new();
    private readonly HashSet<string> _declaredNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _templateNames = new(StringComparer.Ordinal);
    private readonly HashSet<XObject> _reportedSources = [];
    private readonly Dictionary<XElement, BindingScope> _bindingScopes = [];

    private CodeBuilder _current;
    private INamedTypeSymbol _owner = null!;
    private XElement? _rootElement;
    private string? _scopeExpression;
    private string _resourceAnchor = "this";
    private bool _ownerIsResourceDictionary;
    private int _variableCounter;
    private int _compiledBindingCounter;
    private int _templateDepth;

    public XamlCompiler(SourceProductionContext production, string filePath, string? text, Compilation compilation)
    {
        _production = production;
        _filePath = filePath;
        _text = text;
        _compilation = compilation;
        _nullableAware = compilation is CSharpCompilation csharp && csharp.LanguageVersion >= LanguageVersion.CSharp8;
        _current = _initialize;
    }

    // 7.3 不认识可空注解与空值宽容后缀（C# 8）：生成器按项目的语言版本决定是否写出它们。
    private string TypeName(ITypeSymbol type) => SyntaxHelpers.TypeName(type, _nullableAware);

    private string NullForgiven(string expression) => _nullableAware ? expression + "!" : expression;

    public void Run()
    {
        var text = _text;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        XDocument document;
        try
        {
            // native: 是内置前缀：作者不写 xmlns:native，解析前把声明补到根元素上。
            using var reader = new StringReader(EnsureNativeNamespace(text!));
            document = XDocument.Load(reader, LoadOptions.SetLineInfo);
        }
        catch (XmlException exception)
        {
            Report(Diagnostics.ParseError, null, exception.Message);
            return;
        }

        var root = document.Root;
        if (root is null)
        {
            return;
        }

        _rootElement = root;

        var classAttribute = root.Attribute(XName.Get("Class", SyntaxHelpers.XamlNamespace));
        if (classAttribute is null || string.IsNullOrWhiteSpace(classAttribute.Value))
        {
            Report(Diagnostics.MissingClass, root);
            return;
        }

        var owner = _compilation.GetTypeByMetadataName(classAttribute.Value.Trim());
        if (owner is null)
        {
            Report(Diagnostics.ClassNotFound, classAttribute, classAttribute.Value);
            return;
        }

        if (!SyntaxHelpers.IsPartial(owner))
        {
            Report(Diagnostics.NotPartial, classAttribute, owner.Name);
            return;
        }

        if (!IsVisualElement(owner) && !IsResourceDictionary(owner) && !IsWindow(owner))
        {
            Report(Diagnostics.UnsupportedRoot, root, root.Name.LocalName, owner.Name);
            return;
        }

        // ResolveElementType needs the owning type to resolve unprefixed local names, including the root itself.
        _owner = owner;

        var rootType = ResolveElementType(root);
        if (rootType is not null && !CanAssign(owner, rootType))
        {
            Report(Diagnostics.UnsupportedRoot, root, root.Name.LocalName, owner.Name);
        }

        EmitRoot(root);

        var existing = owner.GetMembers("InitializeComponent");
        if (existing.Length > 0)
        {
            var location = existing
                .SelectMany(static member => member.Locations)
                .FirstOrDefault(static location => location.IsInSource)
                ?? GetLocation(root);

            ReportAt(Diagnostics.InitializeComponentAlreadyDeclared, location, owner.Name);
            return;
        }

        var members = new CodeBuilder();
        var fields = _fields.ToString().TrimEnd('\n');
        if (fields.Length > 0)
        {
            members.Raw(fields);
            members.Line();
        }

        members.Open("private void InitializeComponent()");
        members.Raw(_initialize.ToString().TrimEnd('\n'));
        members.Close();

        var helpers = _helpers.ToString().TrimEnd('\n');
        if (helpers.Length > 0)
        {
            members.Line();
            members.Raw(helpers);
        }

        var compiledHelpers = _compiledHelpers.ToString().TrimEnd('\n');
        if (compiledHelpers.Length > 0)
        {
            members.Line();
            members.Raw(compiledHelpers);
        }

        var header = _nullableAware ? "// <auto-generated/>\n#nullable enable\n" : "// <auto-generated/>\n";
        var code = header + SyntaxHelpers.WrapInPartialType(owner, members.ToString());
        var hint = $"Xaml.{SyntaxHelpers.SanitizeIdentifier(Path.GetFileNameWithoutExtension(_filePath))}.{SyntaxHelpers.StableSuffix(_filePath)}.g.cs";
        _production.AddSource(hint, SourceText.From(code, Encoding.UTF8));
    }

    // native: 是内置前缀：作者不需要写 xmlns:native。XML 解析器要求前缀已声明，所以解析前把声明补进根开始标签。
    private static string EnsureNativeNamespace(string text)
    {
        const string declaration = " xmlns:native=\"clr-namespace:System.Windows.Forms;assembly=System.Windows.Forms\"";
        if (text.IndexOf("native:", StringComparison.Ordinal) < 0)
        {
            return text;
        }

        var index = 0;
        while (true)
        {
            index = text.IndexOf('<', index);
            if (index < 0 || index + 1 >= text.Length)
            {
                return text;
            }

            if (text[index + 1] == '?')
            {
                var end = text.IndexOf("?>", index + 2, StringComparison.Ordinal);
                if (end < 0) return text;
                index = end + 2;
                continue;
            }

            if (string.CompareOrdinal(text, index, "<!--", 0, 4) == 0)
            {
                var end = text.IndexOf("-->", index + 4, StringComparison.Ordinal);
                if (end < 0) return text;
                index = end + 3;
                continue;
            }

            if (text[index + 1] == '!')
            {
                var end = text.IndexOf('>', index + 2);
                if (end < 0) return text;
                index = end + 1;
                continue;
            }

            break;
        }

        var tagEnd = FindTagEnd(text, index + 1);
        if (tagEnd < 0)
        {
            return text;
        }

        var tag = text.Substring(index, tagEnd - index + 1);
        if (tag.Contains("xmlns:native", StringComparison.Ordinal))
        {
            return text;
        }

        var insertAt = tagEnd;
        var previous = insertAt - 1;
        while (previous > index && char.IsWhiteSpace(text[previous]))
        {
            previous--;
        }

        // 自闭合标签：声明插在 '/' 前面，不能插到 '>' 前。
        if (text[previous] == '/')
        {
            insertAt = previous;
        }

        return text.Insert(insertAt, declaration);
    }

    private static int FindTagEnd(string text, int start)
    {
        char quote = '\0';
        for (var index = start; index < text.Length; index++)
        {
            var character = text[index];
            if (quote != '\0')
            {
                if (character == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (character is '"' or '\'')
            {
                quote = character;
                continue;
            }

            if (character == '>')
            {
                return index;
            }
        }

        return -1;
    }

    private void EmitRoot(XElement root)
    {
        _scopeExpression = null;
        _resourceAnchor = "this";

        if (IsResourceDictionary(_owner))
        {
            _ownerIsResourceDictionary = true;
            EmitResourceDictionaryRoot(root);
            return;
        }

        if (IsWindow(_owner))
        {
            EmitWindowRoot(root);
            return;
        }

        foreach (var element in root.Elements())
        {
            if (IsResourcesProperty(element))
            {
                EmitResources(element, "this", _owner);
            }
        }

        ApplyAttributes(root, _owner, "this");
        ProcessChildren(root, _owner, "this");
    }

    // Window 的根元素就是窗口本身，所以子元素写 Content；它下面没有视觉父级可以 Add。
    private void EmitWindowRoot(XElement root)
    {
        foreach (var element in root.Elements())
        {
            if (IsResourcesProperty(element))
            {
                EmitResources(element, "this", _owner);
            }
        }

        ApplyAttributes(root, _owner, "this", windowRoot: true);

        var hasContent = false;
        foreach (var element in root.Elements())
        {
            if (IsResourcesProperty(element))
            {
                continue;
            }

            if (IsPropertyElement(element))
            {
                if (element.Name.LocalName.EndsWith(".Content", StringComparison.Ordinal))
                {
                    hasContent = true;
                }

                EmitPropertyElement(element, _owner, "this", windowRoot: true);
                continue;
            }

            if (hasContent)
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    element,
                    "A Window takes one content root; wrap sibling elements in a container.");
                continue;
            }

            var type = ResolveElementType(element);
            if (type is null)
            {
                if (!IsReported(element))
                {
                    Report(Diagnostics.UnknownType, element, element.Name.LocalName);
                }

                continue;
            }

            string? expression;
            if (IsNativeControl(type))
            {
                expression = EmitNativeControl(element, type);
            }
            else if (IsVisualElement(type))
            {
                expression = EmitControl(element, type);
            }
            else
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    element,
                    $"'{type.Name}' cannot be the content of a Window; declare a visual element or a native control.");
                continue;
            }

            if (expression is not null)
            {
                _current.Line($"this.Content = {expression};");
                hasContent = true;
            }
        }
    }

    private void EmitResourceDictionaryRoot(XElement root)
    {
        var deferred = new List<string>();
        foreach (var child in root.Elements())
        {
            if (ChildMemberName(child) == "MergedDictionaries")
            {
                EmitMergedDictionaries(child, "this");
                continue;
            }

            EmitDictionaryResource(child, "this", deferred);
        }

        foreach (var line in deferred)
        {
            _current.Line(line);
        }
    }

    private void EmitDictionaryResource(XElement resource, string targetExpression, List<string> deferred)
    {
        var key = resource.Attribute(XName.Get("Key", SyntaxHelpers.XamlNamespace))?.Value;
        var localName = resource.Name.LocalName;

        if (localName is "Style" or "VisualStyle")
        {
            EmitVisualStyleResource(resource, key, targetExpression, deferred);
            return;
        }

        if (localName is "ControlTemplate" or "VisualControlTemplate")
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                Report(Diagnostics.UnsupportedResource, resource, "Every visual ControlTemplate resource needs an x:Key.");
                return;
            }

            var template = EmitVisualControlTemplate(resource, key);
            if (template is not null)
            {
                _current.Line($"{targetExpression}[{SyntaxHelpers.Quote(key!)}] = {template};");
            }

            return;
        }

        if (localName == "DataTemplate")
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                Report(Diagnostics.UnsupportedResource, resource, "Every visual DataTemplate resource needs an x:Key.");
                return;
            }

            var template = EmitVisualDataTemplateResource(resource, key!);
            if (template is not null)
            {
                _current.Line($"{targetExpression}[{SyntaxHelpers.Quote(key!)}] = {template};");
            }

            return;
        }

        if (localName == "ItemsPanelTemplate")
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                Report(Diagnostics.UnsupportedResource, resource, "Every ItemsPanelTemplate resource needs an x:Key.");
                return;
            }

            var template = EmitVisualItemsPanelTemplateResource(resource, key!);
            if (template is not null)
            {
                _current.Line($"{targetExpression}[{SyntaxHelpers.Quote(key!)}] = {template};");
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            Report(Diagnostics.UnsupportedResource, resource, "Every visual resource needs an x:Key.");
            return;
        }

        var previousAnchor = _resourceAnchor;
        _resourceAnchor = targetExpression;
        try
        {
            if (TryCreateResourceExpression(resource, out var expression))
            {
                _current.Line($"{targetExpression}[{SyntaxHelpers.Quote(key!)}] = {expression};");
            }
        }
        finally
        {
            _resourceAnchor = previousAnchor;
        }
    }

    private void EmitMergedDictionaries(XElement merged, string targetExpression)
    {
        foreach (var child in merged.Elements())
        {
            if (child.Attribute("Source") is not null)
            {
                Report(
                    Diagnostics.UnsupportedResource,
                    child,
                    "A merged dictionary Source URI needs a runtime loader; use a compiled ResourceDictionary type such as <local:BaseTheme />.");
                continue;
            }

            var type = ResolveElementType(child);
            if (type is null)
            {
                if (!IsReported(child))
                {
                    Report(Diagnostics.UnknownType, child, child.Name.LocalName);
                }

                continue;
            }

            if (!IsResourceDictionary(type)
                || type is not INamedTypeSymbol named
                || named.IsAbstract
                || !HasPublicParameterlessConstructor(named))
            {
                Report(
                    Diagnostics.UnsupportedResource,
                    child,
                    $"'{type.Name}' must be a concrete ResourceDictionary with a public parameterless constructor.");
                continue;
            }

            var variable = NextVariable();
            _current.Line($"var {variable} = new {TypeName(type)}();");
            if (child.Name.LocalName == "ResourceDictionary")
            {
                var previousDictionary = _ownerIsResourceDictionary;
                _ownerIsResourceDictionary = true;
                try
                {
                    var deferred = new List<string>();
                    EmitDictionaryResources(child, variable, deferred);
                    foreach (var line in deferred)
                    {
                        _current.Line(line);
                    }
                }
                finally
                {
                    _ownerIsResourceDictionary = previousDictionary;
                }
            }

            _current.Line($"{targetExpression}.MergedDictionaries.Add({variable});");
        }
    }

    private void EmitDictionaryResources(XElement container, string targetExpression, List<string> deferred)
    {
        foreach (var child in container.Elements())
        {
            if (ChildMemberName(child) == "MergedDictionaries")
            {
                EmitMergedDictionaries(child, targetExpression);
                continue;
            }

            EmitDictionaryResource(child, targetExpression, deferred);
        }
    }

    private string ResourceGet(string typeName, string? key, string? anchor = null)
    {
        if (key is null) throw new ArgumentNullException(nameof(key));

        var target = anchor ?? _resourceAnchor;
        var quoted = SyntaxHelpers.Quote(key);
        return _ownerIsResourceDictionary
            ? $"{VisualFqn("VisualResourceLookup")}.GetFromDictionary<{typeName}>({target}, {quoted})"
            : $"{VisualFqn("VisualResourceLookup")}.Get<{typeName}>({target}, {quoted})";
    }

    private void ProcessChildren(XElement element, ITypeSymbol elementType, string elementExpression)
    {
        var parentIsVisual = IsVisualElement(elementType);

        foreach (var child in element.Elements())
        {
            if (IsResourcesProperty(child))
            {
                continue;
            }

            if (IsPropertyElement(child))
            {
                EmitPropertyElement(child, elementType, elementExpression);
                continue;
            }

            var type = ResolveElementType(child);
            if (type is null)
            {
                if (!IsReported(child))
                {
                    Report(Diagnostics.UnknownType, child, child.Name.LocalName);
                }

                continue;
            }

            if (parentIsVisual)
            {
                string? visualExpression;
                if (IsNativeControl(type))
                {
                    visualExpression = EmitNativeControl(child, type);
                }
                else if (IsVisualElement(type))
                {
                    visualExpression = EmitControl(child, type);
                }
                else
                {
                    Report(
                        Diagnostics.UnsupportedConstruct,
                        child,
                        $"'{elementType.Name}' is a visual element and cannot host '{type.Name}'; only visual elements and native controls can be children.");
                    continue;
                }

                if (visualExpression is null)
                {
                    continue;
                }

                var items = FindItemsCollection(elementType);
                if (items is not null)
                {
                    _current.Line($"{elementExpression}.{items.Name}.Add({visualExpression});");
                    continue;
                }

                // Single-content containers (visual UserControl/ContentControl/ScrollViewer) expose Content;
                // assigning it lets their own measure/arrange treat the child as the content slot.
                var contentProperty = FindProperty(elementType, "Content");
                if (contentProperty?.SetMethod is not null
                    && !IsCollection(contentProperty.Type)
                    && CanAssign(type, contentProperty.Type))
                {
                    _current.Line($"{elementExpression}.Content = {visualExpression};");
                    continue;
                }

                _current.Line($"{elementExpression}.Add({visualExpression});");
                continue;
            }

            if (IsVisualElement(type))
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    child,
                    $"The visual element '{type.Name}' cannot be added to '{elementType.Name}'; host visual elements under a visual root instead.");
                continue;
            }

            var collection = FindItemsCollection(elementType);
            if (collection is null)
            {
                Report(Diagnostics.UnknownType, child, child.Name.LocalName);
                continue;
            }

            var objectExpression = EmitXamlObject(child, type);
            if (objectExpression is not null)
            {
                _current.Line($"{elementExpression}.{collection.Name}.Add({objectExpression});");
            }
        }
    }

    private string EmitControl(XElement element, ITypeSymbol type)
    {
        var name = GetXName(element);
        var inTemplate = _templateDepth > 0;
        string expression;

        if (!inTemplate
            && !string.IsNullOrEmpty(name)
            && SyntaxFacts.IsValidIdentifier(name)
            && !_declaredNames.Contains(name)
            && !HasMember(_owner, name))
        {
            expression = name;
            _declaredNames.Add(name);
            _fields.Line($"private {TypeName(type)} {name} = {NullForgiven("null")};");
        }
        else
        {
            if (!inTemplate && !string.IsNullOrEmpty(name))
            {
                Report(Diagnostics.DuplicateName, element, name, _owner.Name);
            }

            expression = NextVariable();
        }

        _current.Line($"var {expression} = new {TypeName(type)}();");

        if (!inTemplate && !string.IsNullOrEmpty(name) && expression == name)
        {
            _current.Line($"this.{name} = {expression};");
        }

        if (!string.IsNullOrEmpty(name)
            && _scopeExpression is not null
            && (inTemplate || expression == name))
        {
            // 视觉模板的 x:Name 是模板部件，不是字段；每实例一个 VisualNameScope，GetTemplateChild 从这里取。
            _current.Line($"{_scopeExpression}.Register({SyntaxHelpers.Quote(name!)}, {expression});");
        }

        if (!string.IsNullOrEmpty(name))
        {
            // WPF 的 x:Name 同时就是 FrameworkElement.Name；这里也让 x:Name 写原生 Name，
            // 这样 PART_* 只需写一次，按 Control.Name 解析的附着行为也能找到它。
            // 显式的 Name="..." 属性仍在 ApplyAttributes 里应用，后写覆盖前者。
            _current.Line($"{expression}.Name = {SyntaxHelpers.Quote(name!)};");
        }

        foreach (var child in element.Elements())
        {
            if (IsResourcesProperty(child))
            {
                EmitResources(child, expression, type);
            }
        }

        ApplyAttributes(element, type, expression);
        ProcessChildren(element, type, expression);
        EmitTextContent(element, type, expression);
        return expression;
    }

    // 原生控件在 XAML 里直接写成 <native:Button .../>：生成器把它包进 NativeElement<Button>，
    // 布局属性写到包装元素上，其余属性/事件写到原生控件上。作者从不写 Host。
    private bool CanEmitNativeControl(XElement element, ITypeSymbol type)
    {
        if (type.IsAbstract
            || type is not INamedTypeSymbol named
            || !HasPublicParameterlessConstructor(named))
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                element,
                $"'{type.Name}' needs a public parameterless constructor to be declared as a native element.");
            return false;
        }

        if (_compilation.GetTypeByMetadataName(SyntaxHelpers.NativeElementMetadataName) is null)
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                element,
                "The referenced Easel runtime has no NativeElement; native controls need a runtime that carries them.");
            return false;
        }

        return true;
    }

    private string? EmitNativeControl(XElement element, ITypeSymbol type)
    {
        if (!CanEmitNativeControl(element, type))
        {
            return null;
        }

        var wrapperSymbol = _compilation.GetTypeByMetadataName(SyntaxHelpers.NativeElementMetadataName)!;

        var name = GetXName(element);
        var inTemplate = _templateDepth > 0;
        var wrapperType = SyntaxHelpers.NativeElementFor(type, _nullableAware);
        string expression;

        if (!inTemplate
            && !string.IsNullOrEmpty(name)
            && SyntaxFacts.IsValidIdentifier(name)
            && !_declaredNames.Contains(name)
            && !HasMember(_owner, name))
        {
            expression = name;
            _declaredNames.Add(name);
            _fields.Line($"private {wrapperType} {name} = {NullForgiven("null")};");
        }
        else
        {
            if (!inTemplate && !string.IsNullOrEmpty(name))
            {
                Report(Diagnostics.DuplicateName, element, name, _owner.Name);
            }

            expression = NextVariable();
        }

        _current.Line($"var {expression} = new {wrapperType}();");

        if (!inTemplate && !string.IsNullOrEmpty(name) && expression == name)
        {
            _current.Line($"this.{name} = {expression};");
        }

        if (!string.IsNullOrEmpty(name))
        {
            // x:Name 指向包装元素（它才是视觉树里的节点）；原生控件同时拿到同名 Name，方便 Control.Name 查找。
            _current.Line($"{expression}.Name = {SyntaxHelpers.Quote(name!)};");
            _current.Line($"{expression}.Native.Name = {SyntaxHelpers.Quote(name!)};");
            if (_scopeExpression is not null && (inTemplate || expression == name))
            {
                _current.Line($"{_scopeExpression}.Register({SyntaxHelpers.Quote(name!)}, {expression});");
            }
        }

        ApplyNativeAttributes(element, type, wrapperSymbol, expression);

        var children = new List<(XElement Element, ITypeSymbol Type, bool Native)>();
        var nativeCount = 0;
        var visualCount = 0;
        foreach (var child in element.Elements())
        {
            if (IsResourcesProperty(child))
            {
                EmitResources(child, expression, wrapperSymbol);
                continue;
            }

            if (IsPropertyElement(child))
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    child,
                    $"'{child.Name.LocalName}' is not supported on a native element; write native members as attributes and declare visual content directly.");
                continue;
            }

            var childType = ResolveElementType(child);
            if (childType is null)
            {
                if (!IsReported(child))
                {
                    Report(Diagnostics.UnknownType, child, child.Name.LocalName);
                }

                continue;
            }

            if (IsNativeControl(childType))
            {
                nativeCount++;
                children.Add((child, childType, true));
                continue;
            }

            if (!IsVisualElement(childType))
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    child,
                    $"'{childType.Name}' is neither a visual element nor a native control and cannot be nested in a native element.");
                continue;
            }

            visualCount++;
            children.Add((child, childType, false));
        }

        if (nativeCount == 0)
        {
            // 纯视觉内容仍只接受一个根。
            if (visualCount > 1)
            {
                foreach (var (child, _, _) in children.Skip(1))
                {
                    Report(
                        Diagnostics.UnsupportedConstruct,
                        child,
                        "A native element hosts a single visual content root; nest a panel such as <StackPanel> for more children.");
                }
            }
            else if (visualCount == 1)
            {
                var (child, childType, _) = children[0];
                var content = EmitControl(child, childType);
                _current.Line($"{expression}.Content = {content};");
            }
        }
        else if (nativeCount == 1 && visualCount == 0)
        {
            var (child, childType, _) = children[0];
            var content = EmitNativeControl(child, childType);
            if (content is not null)
            {
                _current.Line($"{expression}.Content = {content};");
            }
        }
        else
        {
            // 原生子级没有 Easel 布局算法：默认包一层纵向 StackPanel，按文档顺序摆放。
            var panel = NextVariable();
            _current.Line($"var {panel} = new global::{SyntaxHelpers.VisualControlsNamespace}.StackPanel();");
            foreach (var (child, childType, isNative) in children)
            {
                var childExpression = isNative
                    ? EmitNativeControl(child, childType)
                    : EmitControl(child, childType);
                if (childExpression is not null)
                {
                    _current.Line($"{panel}.Add({childExpression});");
                }
            }

            _current.Line($"{expression}.Content = {panel};");
        }

        // 原生控件的文本体 ( <native:Button>OK</native:Button> ) 落到 Text 等属性上。
        EmitTextContent(element, type, $"{expression}.Native");
        return expression;
    }

    private static readonly HashSet<string> NativeLayoutMembers = new(StringComparer.Ordinal)
    {
        "Margin",
        "Width",
        "Height",
        "MinWidth",
        "MinHeight",
        "MaxWidth",
        "MaxHeight",
        "HorizontalAlignment",
        "VerticalAlignment",
        "Visibility",
        "IsEnabled",
        "DataContext",
        "CornerRadius",
        "BorderBrush",
        "BorderThickness",
        "Opacity",
        "IsSnapshot",
    };

    // 属性路由：布局/附加属性 -> 包装元素；其余 CLR 属性与事件 -> 原生控件。
    private void ApplyNativeAttributes(XElement element, ITypeSymbol nativeType, ITypeSymbol wrapperType, string wrapperExpression)
    {
        var nativeExpression = $"{wrapperExpression}.Native";
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration)
            {
                continue;
            }

            if (attribute.Name.NamespaceName == SyntaxHelpers.XamlNamespace)
            {
                continue;
            }

            var memberName = attribute.Name.LocalName;

            if (memberName.IndexOf('.') >= 0)
            {
                // Grid.Row / Canvas.Left / DockPanel.Dock 等附加属性挂在包装元素上，照常走视觉布局。
                EmitVisualAttachedAttribute(attribute, wrapperExpression);
                continue;
            }

            if (memberName == "Name")
            {
                var quoted = SyntaxHelpers.Quote(attribute.Value);
                _current.Line($"{wrapperExpression}.Name = {quoted};");
                _current.Line($"{nativeExpression}.Name = {quoted};");
                continue;
            }

            if (memberName == "Style")
            {
                EmitVisualStyleAttribute(attribute, wrapperExpression);
                continue;
            }

            if (memberName == "Padding")
            {
                // Padding 是原生控件自己的内边距；视觉内容区由 DisplayRectangle 决定，不再二次内缩。
                var padding = FindProperty(nativeType, memberName);
                if (padding is not null)
                {
                    EmitObjectPropertyValue(attribute, nativeExpression, padding);
                    continue;
                }
            }

            if (memberName == "Opacity" && !HasSnapshotFlag(element))
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    attribute,
                    "Opacity on a live native element has no effect; set IsSnapshot=\"True\" to paint the control as a bitmap (loses live input and IME).");
            }

            if (memberName is "BorderBrush" or "BorderThickness" && !HasSnapshotFlag(element))
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    attribute,
                    $"{memberName} on a live native element has no effect; the control paints its own frame. Set IsSnapshot=\"True\" to draw a visual border.");
            }

            if (memberName == "Transform")
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    attribute,
                    "Transform on a native element needs IsSnapshot=\"True\" and is set in code-behind; XAML has no matrix literal.");
                continue;
            }

            if (NativeLayoutMembers.Contains(memberName)
                && FindProperty(wrapperType, memberName) is { } layoutProperty)
            {
                EmitVisualPropertyValue(attribute, wrapperExpression, layoutProperty);
                continue;
            }

            if (memberName is "Dock" or "Anchor")
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    attribute,
                    $"'{memberName}' is owned by the visual layout on a native element; use Width/Height/Margin/alignment instead.");
                continue;
            }

            var property = FindProperty(nativeType, memberName);
            if (property is not null)
            {
                if (!EmitNativePropertyBinding(attribute, wrapperExpression, nativeType, property))
                {
                    EmitObjectPropertyValue(attribute, nativeExpression, property);
                }

                continue;
            }

            var eventSymbol = FindEvent(nativeType, memberName);
            if (eventSymbol is not null)
            {
                EmitEvent(attribute, nativeExpression, eventSymbol, attribute.Value);
                continue;
            }

            if (FindProperty(wrapperType, memberName) is not null)
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    attribute,
                    $"'{memberName}' is a visual property and does not apply to a native control; use the native member (for example BackColor/ForeColor) or set it in code-behind.");
                continue;
            }

            Report(Diagnostics.UnknownMember, attribute, nativeType.Name, memberName);
        }
    }

    // 原生 CLR 属性没有 DP：绑定/动态资源写到 NativePropertyBinding 的代理附加属性上，回调再转写原生控件。
    private bool EmitNativePropertyBinding(
        XAttribute attribute,
        string wrapperExpression,
        ITypeSymbol nativeType,
        IPropertySymbol property)
    {
        if (!TryParseMarkup(attribute.Value, out var extension, out var arguments, out var positional))
        {
            return false;
        }

        if (extension is not ("Binding" or "TemplateBinding" or "DynamicResource" or "x:DynamicResource"))
        {
            return false;
        }

        if (property.SetMethod is null)
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                attribute,
                $"'{property.Name}' is read-only; a binding or dynamic resource cannot write it.");
            return true;
        }

        var propertyAccess =
            "global::Easel.Visuals.Controls.NativePropertyBinding.For("
            + $"typeof({SyntaxHelpers.TypeNameForTypeof(nativeType)}), {SyntaxHelpers.Quote(property.Name)})";

        if (extension is "DynamicResource" or "x:DynamicResource")
        {
            var key = arguments.TryGetValue("Key", out var explicitKey) ? explicitKey : positional;
            if (string.IsNullOrEmpty(key))
            {
                Report(Diagnostics.UnsupportedResource, attribute, "A DynamicResource reference needs a key.");
                return true;
            }

            var typeName = TypeName(property.Type);
            _current.Line(
                $"{VisualFqn("VisualResourceLookup")}.BindDynamic<{typeName}>({wrapperExpression}, {SyntaxHelpers.Quote(key!)}, "
                + $"__v => {wrapperExpression}.SetValue({propertyAccess}, __v), "
                + $"() => {wrapperExpression}.ClearValue({propertyAccess}), {propertyAccess});");
            return true;
        }

        var binding = BuildBindingExpression(
            attribute,
            property.Type,
            arguments,
            positional,
            templateBinding: extension == "TemplateBinding",
            allowTwoWay: true);
        if (binding is null)
        {
            return true;
        }

        _current.Line(
            $"{SyntaxHelpers.Fqn("VisualBindingOperations")}.Bind({wrapperExpression}, {propertyAccess}, {binding});");
        if (IsTwoWay(arguments))
        {
            // 控件自己改了值：写回代理属性，TwoWay 绑定再把值写进源。
            _current.Line(
                "global::Easel.Visuals.Controls.NativePropertyBinding.TrackTwoWay("
                + $"{wrapperExpression}, {propertyAccess}, {SyntaxHelpers.Quote(property.Name)});");
        }

        return true;
    }

    private static bool IsTwoWay(Dictionary<string, string> arguments)
        => arguments.TryGetValue("Mode", out var mode)
           && (string.Equals(mode, "TwoWay", StringComparison.OrdinalIgnoreCase)
               || string.Equals(mode, "OneWayToSource", StringComparison.OrdinalIgnoreCase));

    private static bool HasSnapshotFlag(XElement element)
        => element.Attribute("IsSnapshot") is { } attribute
           && string.Equals(attribute.Value, "True", StringComparison.OrdinalIgnoreCase);

    private static bool IsNativeControl(ITypeSymbol type)
        => SyntaxHelpers.DerivesFrom(type, SyntaxHelpers.ControlMetadataName)
           && !SyntaxHelpers.DerivesFrom(type, SyntaxHelpers.VisualElementMetadataName);

    // 返回 null 表示这个对象无法生成（已报诊断）：调用方要跳过赋值，不能把一个未声明的变量写进代码。
    private string? EmitXamlObject(XElement element, ITypeSymbol type)
    {
        // 视觉元素必须走 EmitControl：只有它生成 x:Name 字段并递归用 Add 挂子项。
        if (IsVisualElement(type))
        {
            return EmitControl(element, type);
        }

        // 原生控件走 NativeElement；它在视觉树里同样是一个 VisualElement 子项。
        if (IsNativeControl(type))
        {
            return EmitNativeControl(element, type);
        }

        if (type.IsAbstract
            || type is not INamedTypeSymbol named
            || named.IsGenericType
            || !HasPublicParameterlessConstructor(named))
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                element,
                $"'{type.Name}' needs a public parameterless constructor to be declared in XAML.");
            return null;
        }

        var variable = NextVariable();
        _current.Line($"var {variable} = new {TypeName(type)}();");
        ApplyAttributes(element, type, variable);

        foreach (var child in element.Elements())
        {
            if (IsPropertyElement(child))
            {
                EmitObjectPropertyElement(child, type, variable);
                continue;
            }

            var childType = ResolveElementType(child);
            if (childType is null)
            {
                if (!IsReported(child))
                {
                    Report(Diagnostics.UnknownType, child, child.Name.LocalName);
                }

                continue;
            }

            var collection = FindItemsCollection(type);
            if (collection is null)
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    child,
                    $"'{type.Name}' has no item collection to receive '{child.Name.LocalName}'.");
                continue;
            }

            var childExpression = EmitXamlObject(child, childType);
            if (childExpression is not null)
            {
                _current.Line($"{variable}.{collection.Name}.Add({childExpression});");
            }
        }

        EmitTextContent(element, type, variable);
        return variable;
    }

    private void EmitObjectPropertyElement(
        XElement propertyElement,
        ITypeSymbol ownerType,
        string ownerExpression)
    {
        var fullName = propertyElement.Name.LocalName;
        var memberName = fullName.Substring(fullName.LastIndexOf('.') + 1);
        var property = FindProperty(ownerType, memberName);
        if (property is null)
        {
            Report(Diagnostics.UnknownMember, propertyElement, ownerType.Name, memberName);
            return;
        }

        if (IsCollection(property.Type))
        {
            var children = propertyElement.Elements().ToArray();
            if (children.Length == 0)
            {
                return;
            }

            foreach (var child in children)
            {
                if (IsPropertyElement(child))
                {
                    continue;
                }

                var childType = ResolveElementType(child);
                if (childType is null)
                {
                    if (!IsReported(child))
                    {
                        Report(Diagnostics.UnknownType, child, child.Name.LocalName);
                    }

                    continue;
                }

                var childExpression = EmitXamlObject(child, childType);
                if (childExpression is not null)
                {
                    _current.Line($"{ownerExpression}.{property.Name}.Add({childExpression});");
                }
            }

            return;
        }

        var content = propertyElement.Elements().FirstOrDefault(child => !IsPropertyElement(child));
        if (content is not null)
        {
            var contentType = ResolveElementType(content);
            if (contentType is null)
            {
                if (!IsReported(content))
                {
                    Report(Diagnostics.UnknownType, content, content.Name.LocalName);
                }

                return;
            }

            var contentExpression = EmitXamlObject(content, contentType);
            if (contentExpression is not null)
            {
                _current.Line($"{ownerExpression}.{property.Name} = {contentExpression};");
            }

            return;
        }

        var literal = CreateLiteralExpression(property.Type, propertyElement.Value, propertyElement);
        if (literal is not null)
        {
            _current.Line($"{ownerExpression}.{property.Name} = {literal};");
        }
    }

    private static IPropertySymbol? FindItemsCollection(ITypeSymbol type)
    {
        foreach (var name in new[] { "Items", "DropDownItems" })
        {
            var property = FindProperty(type, name);
            if (property is not null && IsCollection(property.Type))
            {
                return property;
            }
        }

        return null;
    }

    /// <summary>
    /// Writes an element's text body to its content property.
    /// </summary>
    /// <remarks>
    /// WPF and Avalonia authors write <c>&lt;Button&gt;OK&lt;/Button&gt;</c> rather than a <c>Content</c> attribute.
    /// The text body is accepted only when the element has no child elements; mixed content stays unsupported.
    /// </remarks>
    private void EmitTextContent(XElement element, ITypeSymbol type, string expression)
    {
        if (element.Elements().Any())
        {
            return;
        }

        var text = element.Value;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var property = FindProperty(type, "Content") ?? FindProperty(type, "Text");
        if (property is null || property.SetMethod is null)
        {
            return;
        }

        if (!LiteralFactory.TryCreate(property.Type, text.Trim(), _nullableAware, out var valueExpression, out _))
        {
            return;
        }

        _current.Line($"{expression}.{property.Name} = {valueExpression};");
    }

    // Window 的 XAML 尺寸按 DIP 解释；生成代码写 DIP 属性，不直接改 Form 的物理 Width/Height。
    private static string MapWindowDipProperty(string memberName)
        => memberName switch
        {
            "Width" => "WidthDips",
            "Height" => "HeightDips",
            _ => memberName,
        };

    private void ApplyAttributes(XElement element, ITypeSymbol type, string targetExpression, bool windowRoot = false)
    {
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration)
            {
                continue;
            }

            if (attribute.Name.NamespaceName == SyntaxHelpers.XamlNamespace)
            {
                // x:Name / x:Class / x:Key 由编译器消费，其余 x: 属性不在子集内。
                continue;
            }

            var memberName = windowRoot
                ? MapWindowDipProperty(attribute.Name.LocalName)
                : attribute.Name.LocalName;
            var isVisual = IsVisualElement(type);

            if (memberName == "Style")
            {
                if (isVisual)
                {
                    EmitVisualStyleAttribute(attribute, targetExpression);
                }
                else
                {
                    Report(
                        Diagnostics.UnsupportedConstruct,
                        attribute,
                        $"'{type.Name}' is not a visual element; a Style attribute applies only to the visual backend.");
                }

                continue;
            }

            if (memberName.IndexOf('.') >= 0)
            {
                if (isVisual)
                {
                    EmitVisualAttachedAttribute(attribute, targetExpression);
                }
                else
                {
                    Report(
                        Diagnostics.UnsupportedConstruct,
                        attribute,
                        $"'{type.Name}' is not a visual element and cannot receive attached properties.");
                }

                continue;
            }

            var property = FindProperty(type, memberName);
            if (property is not null)
            {
                if (isVisual)
                {
                    EmitVisualPropertyValue(attribute, targetExpression, property);
                }
                else
                {
                    EmitObjectPropertyValue(attribute, targetExpression, property);
                }

                continue;
            }

            var eventSymbol = FindEvent(type, memberName);
            if (eventSymbol is not null)
            {
                EmitEvent(attribute, targetExpression, eventSymbol, attribute.Value);
                continue;
            }

            Report(Diagnostics.UnknownMember, attribute, type.Name, memberName);
        }
    }

    // 非视觉对象（菜单项、选择器、自定义动作）仍支持字面量和资源值，但没有 DP 管线，不能附着绑定。
    private void EmitObjectPropertyValue(XObject source, string targetExpression, IPropertySymbol property)
    {
        if (property.SetMethod is null)
        {
            Report(Diagnostics.UnsupportedConstruct, source, $"'{property.Name}' is read-only in XAML.");
            return;
        }

        if (!TryParseMarkup(attributeValue(source), out var extension, out var arguments, out var positional))
        {
            var literal = CreateLiteralExpression(property.Type, attributeValue(source), source);
            if (literal is not null)
            {
                _current.Line($"{targetExpression}.{property.Name} = {literal};");
            }

            return;
        }

        switch (extension)
        {
            case "x:Null":
            case "Null":
                _current.Line($"{targetExpression}.{property.Name} = null;");
                return;

            case "StaticResource":
                var key = arguments.TryGetValue("Key", out var explicitKey) ? explicitKey : positional;
                if (string.IsNullOrEmpty(key))
                {
                    Report(Diagnostics.UnsupportedResource, source, "A StaticResource reference needs a key.");
                    return;
                }

                _current.Line(
                    $"{targetExpression}.{property.Name} = {ResourceGet(TypeName(property.Type), key)};");
                return;

            case "x:Static":
                var staticExpression = CreateStaticExpression(
                    source,
                    positional ?? (arguments.TryGetValue("Member", out var member) ? member : null));
                if (staticExpression is not null)
                {
                    _current.Line($"{targetExpression}.{property.Name} = {staticExpression};");
                }

                return;

            default:
                Report(
                    Diagnostics.UnsupportedConstruct,
                    source,
                    $"Markup extension '{extension}' is not supported on '{property.ContainingType.Name}.{property.Name}'.");
                return;
        }
    }

    private static string attributeValue(XObject source)
        => source switch
        {
            XAttribute attribute => attribute.Value,
            XElement element => element.Value,
            _ => string.Empty,
        };

    private string? CreateLiteralExpression(ITypeSymbol type, string rawValue, XObject source)
    {
        if (LiteralFactory.TryCreate(type, rawValue, _nullableAware, out var expression, out _))
        {
            return expression;
        }

        if (type.SpecialType is SpecialType.System_Object or SpecialType.System_String)
        {
            return SyntaxHelpers.Quote(UnescapeMarkup(rawValue));
        }

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
        {
            return SyntaxHelpers.Quote(UnescapeMarkup(rawValue));
        }

        // 媒体原语由运行时统一解析（颜色/渐变/路径/点列表），生成器不需要认识每一种字面量。
        if (IsRuntimeConvertedType(type))
        {
            var runtimeType = RuntimeTypeName(type);
            return NullForgiven(
                $"({TypeName(type)}){SyntaxHelpers.Fqn("XamlRuntime")}.ConvertValue("
                + $"{SyntaxHelpers.Quote(UnescapeMarkup(rawValue))}, typeof({runtimeType}))");
        }

        Report(Diagnostics.UnsupportedValue, source, rawValue, type.ToDisplayString());
        return $"{SyntaxHelpers.Fqn("XamlRuntime")}.ConvertValue({SyntaxHelpers.Quote(UnescapeMarkup(rawValue))}, typeof({TypeName(type)}))";
    }

    private string RuntimeTypeName(ITypeSymbol type)
        => TypeName(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated));

    private static bool IsRuntimeConvertedType(ITypeSymbol type)
    {
        // 可空引用类型的 ToDisplayString 会带 '?'（Brush?），先去掉注解再比较。
        var normalized = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        return normalized.ToDisplayString() == "System.Drawing.PointF[]"
            || normalized.ToDisplayString() == "System.Drawing.RectangleF"
            || normalized.ToDisplayString() == "System.Drawing.Rectangle"
            || SyntaxHelpers.DerivesFrom(normalized, "Easel.Brush")
            || SyntaxHelpers.DerivesFrom(normalized, "Easel.Geometry")
            || SyntaxHelpers.DerivesFrom(normalized, "Easel.ImageSource");
    }

    private string? BuildBindingExpression(
        XObject source,
        ITypeSymbol? targetType,
        Dictionary<string, string> arguments,
        string? positional,
        bool templateBinding,
        bool allowTwoWay,
        bool isDataContextTarget = false)
    {
        var path = arguments.TryGetValue("Path", out var explicitPath) ? explicitPath : positional ?? string.Empty;
        var mode = arguments.TryGetValue("Mode", out var explicitMode) ? explicitMode : "OneWay";

        // WPF 的 BindingMode.Default 就是 OneWay；省掉初始化器即落到 Binding.Mode 的默认值。
        if (mode == "Default")
        {
            mode = "OneWay";
        }

        if (mode is not ("OneWay" or "TwoWay" or "OneTime" or "OneWayToSource"))
        {
            Report(Diagnostics.UnsupportedValue, source, mode, targetType?.ToDisplayString() ?? "binding");
            return null;
        }

        if (!allowTwoWay && (mode is "TwoWay" or "OneWayToSource"))
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                source,
                $"{mode} is not supported for attached values on native controls; the binding behaves as OneWay.");
            mode = "OneWay";
        }

        var initializers = new List<string>();
        if (mode != "OneWay")
        {
            initializers.Add($"Mode = {SyntaxHelpers.Fqn("BindingMode")}.{mode}");
        }

        if (arguments.TryGetValue("ElementName", out var elementName) && !string.IsNullOrEmpty(elementName))
        {
            initializers.Add($"ElementName = {SyntaxHelpers.Quote(elementName)}");
        }

        if (arguments.TryGetValue("RelativeSource", out var relativeSource))
        {
            var relativeExpression = CreateRelativeSourceExpression(source, relativeSource);
            if (relativeExpression is null)
            {
                return null;
            }

            initializers.Add($"RelativeSource = {relativeExpression}");
        }

        if (arguments.TryGetValue("Source", out var sourceValue))
        {
            var sourceExpression = CreateBindingValueExpression(source, sourceValue);
            if (sourceExpression is null)
            {
                return null;
            }

            initializers.Add($"Source = {sourceExpression}");
        }

        if (arguments.TryGetValue("Converter", out var converterValue))
        {
            var converterExpression = CreateBindingValueExpression(source, converterValue);
            if (converterExpression is null)
            {
                return null;
            }

            initializers.Add($"Converter = ({SyntaxHelpers.Fqn("IValueConverter")}){converterExpression}");
        }

        if (arguments.TryGetValue("ConverterParameter", out var converterParameter))
        {
            var parameterExpression = CreateBindingValueExpression(source, converterParameter);
            if (parameterExpression is null)
            {
                return null;
            }

            initializers.Add($"ConverterParameter = {parameterExpression}");
        }

        if (arguments.TryGetValue("ConverterCulture", out var converterCulture))
        {
            // 空串在 .NET 里就是固定区域性，与 WPF 把 ConverterCulture="" 解析成 InvariantCulture 一致。
            initializers.Add(
                $"ConverterCulture = global::System.Globalization.CultureInfo.GetCultureInfo({SyntaxHelpers.Quote(converterCulture)})");
        }

        if (arguments.TryGetValue("StringFormat", out var stringFormat))
        {
            // XAML 的 "{}" 前缀是转义：只有格式串自己要以 "{" 开头时才写它，不能原样交给 string.Format。
            initializers.Add($"StringFormat = {SyntaxHelpers.Quote(UnescapeMarkup(stringFormat))}");
        }

        if (arguments.TryGetValue("FallbackValue", out var fallbackValue))
        {
            var fallbackExpression = CreateBindingValueExpression(source, fallbackValue);
            if (fallbackExpression is null)
            {
                return null;
            }

            initializers.Add($"FallbackValue = {fallbackExpression}");
        }

        if (arguments.TryGetValue("TargetNullValue", out var targetNullValue))
        {
            var targetNullExpression = CreateBindingValueExpression(source, targetNullValue);
            if (targetNullExpression is null)
            {
                return null;
            }

            initializers.Add($"TargetNullValue = {targetNullExpression}");
        }

        if (arguments.TryGetValue("UpdateSourceTrigger", out var updateTrigger))
        {
            if (updateTrigger is not ("Default" or "PropertyChanged" or "LostFocus" or "Explicit"))
            {
                Report(Diagnostics.UnsupportedValue, source, updateTrigger, "UpdateSourceTrigger");
                return null;
            }

            initializers.Add($"UpdateSourceTrigger = {SyntaxHelpers.Fqn("UpdateSourceTrigger")}.{updateTrigger}");
        }

        // 四个校验开关此前被静默丢弃；未知值必须报错，否则 `ValidatesOnExceptions="true "` 看似生效实则没挂上。
        foreach (var validationFlag in new[]
                 {
                     "ValidatesOnExceptions",
                     "NotifyOnValidationError",
                     "ValidatesOnDataErrors",
                     "ValidatesOnNotifyDataErrors",
                 })
        {
            if (!arguments.TryGetValue(validationFlag, out var flagText))
            {
                continue;
            }

            if (!bool.TryParse(flagText, out var flagValue))
            {
                Report(Diagnostics.UnsupportedValue, source, flagText, validationFlag);
                return null;
            }

            initializers.Add($"{validationFlag} = {(flagValue ? "true" : "false")}");
        }

        var reader = templateBinding || isDataContextTarget
            ? null
            : TryEmitCompiledBindingReader(source, path, mode, arguments);
        var typeName = reader is not null
            ? SyntaxHelpers.Fqn("CompiledBinding")
            : templateBinding ? SyntaxHelpers.Fqn("TemplateBinding") : SyntaxHelpers.Fqn("Binding");
        var expression = reader is not null
            ? $"new {typeName}({SyntaxHelpers.Quote(path)}, {reader})"
            : $"new {typeName}({SyntaxHelpers.Quote(path)})";
        if (initializers.Count > 0)
        {
            expression += $" {{ {string.Join(", ", initializers)} }}";
        }

        return expression;
    }

    private string? CreateBindingValueExpression(XObject source, string rawValue)
    {
        if (TryParseMarkup(rawValue, out var extension, out var arguments, out var positional))
        {
            switch (extension)
            {
                case "x:Null":
                case "Null":
                    return "null";

                case "StaticResource":
                    var key = arguments.TryGetValue("Key", out var explicitKey) ? explicitKey : positional;
                    if (string.IsNullOrEmpty(key))
                    {
                        Report(Diagnostics.UnsupportedResource, source, "A StaticResource reference needs a key.");
                        return null;
                    }

                    return ResourceGet("object", key);

                case "x:Static":
                    var memberPath = positional
                        ?? (arguments.TryGetValue("Member", out var member) ? member : null);
                    return CreateStaticExpression(source, memberPath);

                default:
                    Report(Diagnostics.UnsupportedConstruct, source, $"Markup extension '{extension}' is not supported in a binding value.");
                    return null;
            }
        }

        return SyntaxHelpers.Quote(UnescapeMarkup(rawValue));
    }

    private string? CreateStaticExpression(XObject source, string? memberPath)
    {
        if (string.IsNullOrWhiteSpace(memberPath))
        {
            Report(Diagnostics.UnsupportedValue, source, memberPath ?? string.Empty, "x:Static member");
            return null;
        }

        var text = memberPath!.Trim();
        for (var dot = text.LastIndexOf('.'); dot > 0; dot = text.LastIndexOf('.', dot - 1))
        {
            var typeName = text.Substring(0, dot);
            var memberName = text.Substring(dot + 1);
            var type = ResolveTypeReference(typeName, GetContextElement(source));
            if (type is null)
            {
                continue;
            }

            var member = FindStaticMember(type, memberName);
            if (member is null)
            {
                Report(Diagnostics.UnknownMember, source, type.Name, memberName);
                return null;
            }

            return $"{TypeName(type)}.{member}";
        }

        Report(Diagnostics.UnknownType, source, text);
        return null;
    }

    private static string? FindStaticMember(ITypeSymbol type, string memberName)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers(memberName))
            {
                if (member is IFieldSymbol field && field.IsStatic && !field.IsImplicitlyDeclared)
                {
                    return field.Name;
                }

                if (member is IPropertySymbol property && property.IsStatic && property.GetMethod is not null)
                {
                    return property.Name;
                }
            }
        }

        return null;
    }

    private string? CreateRelativeSourceExpression(XObject source, string rawValue)
    {
        var text = rawValue.Trim();
        string mode;
        Dictionary<string, string> arguments = new(StringComparer.OrdinalIgnoreCase);
        string? positional;

        if (TryParseMarkup(text, out var extension, out var parsedArguments, out var parsedPositional))
        {
            if (extension is not ("RelativeSource" or "x:RelativeSource"))
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    source,
                    "RelativeSource supports only {RelativeSource Self}, {RelativeSource TemplatedParent} or {RelativeSource FindAncestor, AncestorType=...}.");
                return null;
            }

            arguments = parsedArguments;
            positional = parsedPositional;
            mode = positional ?? (arguments.TryGetValue("Mode", out var explicitMode) ? explicitMode : "Self");
        }
        else
        {
            positional = text;
            mode = text;
        }

        if (string.Equals(mode, "Self", StringComparison.OrdinalIgnoreCase))
        {
            return $"{SyntaxHelpers.Fqn("RelativeSource")}.Self";
        }

        if (string.Equals(mode, "TemplatedParent", StringComparison.OrdinalIgnoreCase))
        {
            return $"{SyntaxHelpers.Fqn("RelativeSource")}.TemplatedParent";
        }

        if (!string.Equals(mode, "FindAncestor", StringComparison.OrdinalIgnoreCase))
        {
            Report(Diagnostics.UnsupportedValue, source, mode, "RelativeSourceMode");
            return null;
        }

        if (!arguments.TryGetValue("AncestorType", out var ancestorTypeText))
        {
            Report(Diagnostics.UnsupportedConstruct, source, "A FindAncestor RelativeSource needs an AncestorType.");
            return null;
        }

        var ancestorType = ResolveTypeFromMarkup(source, ancestorTypeText);
        if (ancestorType is null)
        {
            return null;
        }

        var level = 1;
        if (arguments.TryGetValue("AncestorLevel", out var levelText)
            && !int.TryParse(levelText, NumberStyles.Integer, CultureInfo.InvariantCulture, out level))
        {
            Report(Diagnostics.UnsupportedValue, source, levelText, "System.Int32");
            return null;
        }

        return $"new {SyntaxHelpers.Fqn("RelativeSource")}({SyntaxHelpers.Fqn("RelativeSourceMode")}.FindAncestor) "
            + $"{{ AncestorType = typeof({TypeName(ancestorType)}), AncestorLevel = {Math.Max(1, level)} }}";
    }

    private ITypeSymbol? ResolveTypeFromMarkup(XObject source, string rawValue)
    {
        var text = rawValue.Trim();
        if (TryParseMarkup(text, out var extension, out var arguments, out var positional))
        {
            if (extension is not ("x:Type" or "Type"))
            {
                Report(Diagnostics.UnsupportedValue, source, text, "Type");
                return null;
            }

            text = arguments.TryGetValue("TypeName", out var explicitType) ? explicitType : positional ?? string.Empty;
        }

        var type = ResolveTypeReference(text, GetContextElement(source));
        if (type is null)
        {
            Report(Diagnostics.UnknownType, source, text);
        }

        return type;
    }

    private XElement GetContextElement(XObject source)
        => source as XElement ?? (source as XAttribute)?.Parent ?? _rootElement!;

    private readonly struct BindingScope
    {
        public BindingScope(ITypeSymbol? dataType, XAttribute? dataTypeAttribute, bool compileBindings)
        {
            DataType = dataType;
            DataTypeAttribute = dataTypeAttribute;
            CompileBindings = compileBindings;
        }

        public ITypeSymbol? DataType { get; }

        public XAttribute? DataTypeAttribute { get; }

        public bool CompileBindings { get; }
    }

    private sealed class BindingSegment
    {
        public BindingSegment(string name, string indexText, bool hasIndex)
        {
            Name = name;
            IndexText = indexText;
            HasIndex = hasIndex;
        }

        public string Name { get; }

        public string IndexText { get; }

        public bool HasIndex { get; }

        // 非可空引用类型的写回不能用 null 覆盖对象；生成器用 SkipNullWrite 包住 writer。
        public bool SkipNullWrite { get; set; }
    }

    // x:DataType 与 x:CompileBindings 都按最近的 XAML 祖先继承：DataTemplate 给条目类型，子树可以单独关掉编译绑定。
    private BindingScope GetBindingScope(XObject source)
    {
        var element = GetContextElement(source);
        if (_bindingScopes.TryGetValue(element, out var cached))
        {
            return cached;
        }

        ITypeSymbol? dataType = null;
        XAttribute? dataTypeAttribute = null;
        var compileBindings = false;
        var foundDataType = false;
        var foundCompile = false;

        for (var current = element; current is not null; current = current.Parent)
        {
            if (!foundDataType)
            {
                var attribute = current.Attribute(XName.Get("DataType", SyntaxHelpers.XamlNamespace));
                if (attribute is not null)
                {
                    foundDataType = true;
                    dataTypeAttribute = attribute;
                    dataType = ResolveCompileDataType(attribute);
                }
            }

            if (!foundCompile)
            {
                var attribute = current.Attribute(XName.Get("CompileBindings", SyntaxHelpers.XamlNamespace));
                if (attribute is not null)
                {
                    foundCompile = true;
                    if (bool.TryParse(attribute.Value, out var value))
                    {
                        compileBindings = value;
                    }
                    else if (_reportedSources.Add(attribute))
                    {
                        Report(Diagnostics.InvalidBindingDirective, attribute, "CompileBindings", attribute.Value);
                    }
                }
            }

            if (foundDataType && foundCompile)
            {
                break;
            }
        }

        var scope = new BindingScope(dataType, dataTypeAttribute, compileBindings);
        _bindingScopes[element] = scope;
        return scope;
    }

    private ITypeSymbol? ResolveCompileDataType(XAttribute attribute)
    {
        var text = attribute.Value.Trim();
        if (text.StartsWith("{", StringComparison.Ordinal))
        {
            return ResolveTypeFromMarkup(attribute, text);
        }

        var type = ResolveTypeReference(text, attribute.Parent ?? _rootElement!);
        if (type is null && _reportedSources.Add(attribute))
        {
            Report(Diagnostics.InvalidBindingDirective, attribute, "DataType", attribute.Value);
        }

        return type;
    }

    private string? TryEmitCompiledBindingReader(
        XObject source,
        string path,
        string mode,
        Dictionary<string, string> arguments)
    {
        if (string.IsNullOrWhiteSpace(path) || path == ".")
        {
            return null;
        }

        // 显式源与模板绑定的类型不来自 x:DataType；保持运行时路径，交给原解析器。
        if (arguments.ContainsKey("Source")
            || arguments.ContainsKey("ElementName")
            || arguments.ContainsKey("RelativeSource"))
        {
            return null;
        }

        var scope = GetBindingScope(source);
        if (!scope.CompileBindings)
        {
            return null;
        }

        if (scope.DataType is null)
        {
            // 已声明但解析失败的 x:DataType 已有 EASEL_XAML023；这里只报真正缺失的指令。
            if (scope.DataTypeAttribute is null)
            {
                Report(Diagnostics.CompiledBindingNeedsDataType, source, path);
            }

            return null;
        }

        if (!TryParseCompiledSegments(path, out var segments))
        {
            Report(Diagnostics.UnsupportedCompiledBindingPath, source, path, "the path syntax is not supported");
            return null;
        }

        if (scope.DataType.IsStatic || !_compilation.IsSymbolAccessibleWithin(scope.DataType, _owner))
        {
            var attribute = scope.DataTypeAttribute ?? source;
            if (_reportedSources.Add(attribute))
            {
                Report(
                    Diagnostics.InvalidBindingDirective,
                    attribute,
                    "DataType",
                    scope.DataType.ToDisplayString());
            }

            return null;
        }

        var needsWrite = mode is "TwoWay" or "OneWayToSource";
        if (!ValidateCompiledBindingPath(source, path, mode, scope.DataType, segments, needsWrite))
        {
            return null;
        }

        return EmitCompiledBindingReader(scope.DataType, segments, needsWrite);
    }

    private static bool TryParseCompiledSegments(string path, out List<BindingSegment> segments)
    {
        segments = [];
        foreach (var piece in path.Split('.'))
        {
            if (!TryParseCompiledSegment(piece, out var name, out var indexText, out var hasIndex))
            {
                return false;
            }

            segments.Add(new BindingSegment(name, indexText, hasIndex));
        }

        return segments.Count > 0;
    }

    private static bool TryParseCompiledSegment(
        string segment,
        out string name,
        out string indexText,
        out bool hasIndex)
    {
        name = segment;
        indexText = string.Empty;
        hasIndex = false;

        var open = segment.IndexOf('[');
        if (open < 0)
        {
            return segment.Length > 0;
        }

        if (!segment.EndsWith("]", StringComparison.Ordinal))
        {
            return false;
        }

        name = segment.Substring(0, open);
        indexText = segment.Substring(open + 1, segment.Length - open - 2).Trim();
        hasIndex = true;
        return indexText.Length > 0;
    }

    private bool ValidateCompiledBindingPath(
        XObject source,
        string path,
        string mode,
        ITypeSymbol dataType,
        List<BindingSegment> segments,
        bool needsWrite)
    {
        ITypeSymbol? current = dataType;

        for (var index = 0; index < segments.Count; index++)
        {
            var segment = segments[index];
            var isLast = index == segments.Count - 1;

            if (segment.Name.Length > 0 && current is not null)
            {
                var property = FindCompiledProperty(current, segment.Name);
                if (property is null)
                {
                    if (!CanHaveGeneratedMembers(current))
                    {
                        Report(Diagnostics.UnknownCompiledBindingMember, source, current.ToDisplayString(), segment.Name);
                        return false;
                    }

                    // 生成器看不到其他源生成器追加的成员；让 C# 在最终编译里校验这条路径。
                    current = null;
                }
                else
                {
                    if (property.Parameters.Length > 0
                        || property.GetMethod is null
                        || property.GetMethod.IsStatic
                        || !_compilation.IsSymbolAccessibleWithin(property.GetMethod, _owner))
                    {
                        Report(Diagnostics.UnknownCompiledBindingMember, source, current.ToDisplayString(), segment.Name);
                        return false;
                    }

                    if (isLast && !segment.HasIndex && needsWrite)
                    {
                        if (!CanWriteCompiledLeaf(property, source, mode))
                        {
                            return false;
                        }

                        if (current.IsValueType)
                        {
                            Report(
                                Diagnostics.ReadOnlyCompiledBindingLeaf,
                                source,
                                $"{current.ToDisplayString()}.{property.Name}",
                                mode);
                            return false;
                        }

                        segment.SkipNullWrite = IsNonNullableReference(property.Type);
                    }

                    current = property.Type;
                }
            }

            if (segment.HasIndex && current is not null)
            {
                if (!TryResolveCompiledIndexer(
                        current,
                        segment.IndexText,
                        out var valueType,
                        out var writable,
                        out var typed))
                {
                    Report(
                        Diagnostics.UnsupportedCompiledBindingPath,
                        source,
                        path,
                        $"'{current.ToDisplayString()}' has no supported indexer");
                    return false;
                }

                if (!isLast && !typed)
                {
                    Report(
                        Diagnostics.UnsupportedCompiledBindingPath,
                        source,
                        path,
                        $"the indexer on '{current.ToDisplayString()}' yields object, so the rest of the path stays runtime");
                    return false;
                }

                if (isLast && needsWrite)
                {
                    if (current.IsValueType)
                    {
                        Report(Diagnostics.ReadOnlyCompiledBindingLeaf, source, $"{current.ToDisplayString()}[]", mode);
                        return false;
                    }

                    if (!writable)
                    {
                        Report(Diagnostics.ReadOnlyCompiledBindingLeaf, source, $"{current.ToDisplayString()}[]", mode);
                        return false;
                    }

                    segment.SkipNullWrite = valueType is not null && IsNonNullableReference(valueType);
                }

                current = valueType;
            }
        }

        return true;
    }

    // 接口的继承成员不在 BaseType 链上；只在 current 本身是接口时补查 AllInterfaces，
    // 类上的显式接口实现不能按成员名直接访问，仍应报未知成员。
    private static IPropertySymbol? FindCompiledProperty(ITypeSymbol type, string name)
    {
        var property = FindProperty(type, name);
        if (property is not null || type.TypeKind != TypeKind.Interface)
        {
            return property;
        }

        foreach (var candidate in type.AllInterfaces)
        {
            property = FindProperty(candidate, name);
            if (property is not null)
            {
                return property;
            }
        }

        return null;
    }

    private bool IsNonNullableReference(ITypeSymbol type)
        => _nullableAware && type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.NotAnnotated;

    private bool CanWriteCompiledLeaf(IPropertySymbol property, XObject source, string mode)
    {
        if (property.SetMethod is null
            || property.SetMethod.IsStatic
            || property.SetMethod.IsInitOnly
            || !_compilation.IsSymbolAccessibleWithin(property.SetMethod, _owner))
        {
            Report(
                Diagnostics.ReadOnlyCompiledBindingLeaf,
                source,
                $"{property.ContainingType.ToDisplayString()}.{property.Name}",
                mode);
            return false;
        }

        return true;
    }

    private static bool CanHaveGeneratedMembers(ITypeSymbol type)
        => type is INamedTypeSymbol named
           && named.DeclaringSyntaxReferences.Length > 0
           && SyntaxHelpers.IsPartial(named);

    private bool TryResolveCompiledIndexer(
        ITypeSymbol container,
        string indexText,
        out ITypeSymbol? valueType,
        out bool writable,
        out bool typed)
    {
        valueType = null;
        writable = false;
        typed = false;

        var key = indexText.Trim('"', '\'');
        var integer = int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

        if (container is IArrayTypeSymbol array && integer)
        {
            valueType = array.ElementType;
            writable = true;
            typed = true;
            return true;
        }

        var list = FindGenericInterface(container, "System.Collections.Generic.IList<T>");
        if (list is not null && integer)
        {
            valueType = list.TypeArguments[0];
            writable = true;
            typed = true;
            return true;
        }

        var dictionary = FindGenericInterface(container, "System.Collections.Generic.IDictionary<TKey, TValue>");
        if (dictionary is not null && CanConvertIndexKey(dictionary.TypeArguments[0], integer))
        {
            valueType = dictionary.TypeArguments[1];
            writable = true;
            typed = true;
            return true;
        }

        if (integer && FindGenericInterface(container, "System.Collections.IList") is not null)
        {
            valueType = _compilation.GetSpecialType(SpecialType.System_Object);
            writable = true;
            return true;
        }

        if (FindGenericInterface(container, "System.Collections.IDictionary") is not null)
        {
            valueType = _compilation.GetSpecialType(SpecialType.System_Object);
            writable = true;
            return true;
        }

        return false;
    }

    // 生成的键字面量只有 int 与 string 两种；键类型接不住时走非泛型 IDictionary，后面的路径无法保持强类型。
    private static bool CanConvertIndexKey(ITypeSymbol keyType, bool integer)
    {
        if (keyType.SpecialType == SpecialType.System_Object)
        {
            return true;
        }

        if (integer)
        {
            return keyType.SpecialType is SpecialType.System_Byte
                or SpecialType.System_SByte
                or SpecialType.System_Int16
                or SpecialType.System_UInt16
                or SpecialType.System_Int32
                or SpecialType.System_UInt32
                or SpecialType.System_Int64
                or SpecialType.System_UInt64
                or SpecialType.System_Single
                or SpecialType.System_Double
                or SpecialType.System_Decimal;
        }

        return keyType.SpecialType == SpecialType.System_String;
    }

    private static INamedTypeSymbol? FindGenericInterface(ITypeSymbol type, string definition)
    {
        if (type is INamedTypeSymbol named && named.OriginalDefinition.ToDisplayString() == definition)
        {
            return named;
        }

        foreach (var candidate in type.AllInterfaces)
        {
            if (candidate.OriginalDefinition.ToDisplayString() == definition)
            {
                return candidate;
            }
        }

        return null;
    }

    private string EmitCompiledBindingReader(
        ITypeSymbol dataType,
        List<BindingSegment> segments,
        bool needsWrite)
    {
        var methodName = NextCompiledReaderName();
        var nullable = _nullableAware ? "?" : string.Empty;
        _compiledHelpers.Open(
            $"private static bool {methodName}(object{nullable} __source, global::System.Collections.Generic.List<object{nullable}> __nodes, "
            + $"out object{nullable} __value, out global::System.Type __valueType, out global::System.Action<object{nullable}>{nullable} __write)");

        _compiledHelpers.Line("__value = null;");
        _compiledHelpers.Line("__valueType = typeof(object);");
        _compiledHelpers.Line("__write = null;");
        _compiledHelpers.Open($"if (!(__source is {SyntaxHelpers.TypeNameForTypeof(dataType)} __n0))");
        _compiledHelpers.Line("return false;");
        _compiledHelpers.Close();
        _compiledHelpers.Line("__nodes.Add(__n0);");

        var current = "__n0";
        var hop = 0;

        for (var index = 0; index < segments.Count; index++)
        {
            var segment = segments[index];
            var isLast = index == segments.Count - 1;
            string? leafOwner = null;
            string? leafMember = null;
            string? leafIndex = null;
            var leafIsIndex = false;

            if (segment.Name.Length > 0)
            {
                var owner = current;
                var next = "__n" + (++hop).ToString(CultureInfo.InvariantCulture);
                _compiledHelpers.Line($"var {next} = {owner}.{EscapeIdentifier(segment.Name)};");
                current = next;

                if (isLast && !segment.HasIndex)
                {
                    leafOwner = owner;
                    leafMember = segment.Name;
                }
                else
                {
                    EmitCompiledIntermediate(current);
                }
            }

            if (segment.HasIndex)
            {
                var owner = current;
                var next = "__n" + (++hop).ToString(CultureInfo.InvariantCulture);
                var key = FormatIndexKey(segment.IndexText);
                _compiledHelpers.Open($"if (!{SyntaxHelpers.Fqn("CompiledBinding")}.TryGetIndex({owner}, {key}, out var {next}))");
                _compiledHelpers.Line("return false;");
                _compiledHelpers.Close();
                current = next;

                if (isLast)
                {
                    leafOwner = owner;
                    leafIndex = key;
                    leafIsIndex = true;
                }
                else
                {
                    EmitCompiledIntermediate(current);
                }
            }

            if (!isLast)
            {
                continue;
            }

            _compiledHelpers.Line($"__value = {current};");
            _compiledHelpers.Line($"__valueType = {SyntaxHelpers.Fqn("CompiledBinding")}.TypeOf({current});");

            if (!needsWrite || leafOwner is null)
            {
                continue;
            }

            if (leafIsIndex)
            {
                var indexWriter = $"{SyntaxHelpers.Fqn("CompiledBinding")}.CreateIndexWriter({leafOwner}, {leafIndex})";
                _compiledHelpers.Line(
                    $"__write = {WrapNullWrite(segment, indexWriter)};");
            }
            else
            {
                var member = EscapeIdentifier(leafMember!);
                var memberWriter = $"{SyntaxHelpers.Fqn("CompiledBinding")}.CreateWriter({leafOwner}, "
                    + $"(__o, __v) => __o.{member} = {SyntaxHelpers.Fqn("CompiledBinding")}.Coerce(__o.{member}, __v))";
                _compiledHelpers.Line(
                    $"__write = {WrapNullWrite(segment, memberWriter)};");
            }
        }

        _compiledHelpers.Line("return true;");
        _compiledHelpers.Close();
        return methodName;
    }

    private static string WrapNullWrite(BindingSegment segment, string writer)
        => segment.SkipNullWrite
            ? $"{SyntaxHelpers.Fqn("CompiledBinding")}.SkipNullWrite({writer})"
            : writer;

    private void EmitCompiledIntermediate(string current)
    {
        _compiledHelpers.Open($"if (!{SyntaxHelpers.Fqn("CompiledBinding")}.HasValue({current}))");
        _compiledHelpers.Line("return false;");
        _compiledHelpers.Close();
        _compiledHelpers.Line($"__nodes.Add({current});");
    }

    private string NextCompiledReaderName()
    {
        while (true)
        {
            var name = "__EaselCompiledBinding"
                + (++_compiledBindingCounter).ToString(CultureInfo.InvariantCulture);
            if (!HasMember(_owner, name) && !_declaredNames.Contains(name))
            {
                return name;
            }
        }
    }

    private static string FormatIndexKey(string text)
    {
        var key = text.Trim('"', '\'');
        return int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number.ToString(CultureInfo.InvariantCulture)
            : SyntaxHelpers.Quote(key);
    }

    private static string EscapeIdentifier(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static bool IsDataContextProperty(IPropertySymbol property)
        => property.Name == "DataContext"
           && SyntaxHelpers.DerivesFrom(property.ContainingType, SyntaxHelpers.VisualElementMetadataName);


    // 视觉元素的附加属性由生成器直接写依赖属性：值类型在生成期已知，直接 SetValue(Owner.XxxProperty, value)。
    // 属性元素（<Grid.Row>1</Grid.Row>）复用同一条路径。
    private void EmitVisualAttachedAttribute(XAttribute attribute, string targetExpression)
    {
        if (!TryResolveVisualAttachedProperty(attribute.Name.LocalName, attribute, out var dependencyProperty, out var valueType))
        {
            return;
        }

        EmitVisualAttachedValue(attribute, targetExpression, dependencyProperty, valueType, attribute.Value);
    }

    // 视觉附加属性：owner 按视觉层优先解析，显式 clr-namespace 前缀仍优先。属性元素与属性共用这条路径。
    private bool TryResolveVisualAttachedProperty(
        string localName,
        XObject source,
        out string dependencyProperty,
        out ITypeSymbol? valueType)
    {
        dependencyProperty = string.Empty;
        valueType = null;
        var dot = localName.IndexOf('.');
        if (dot <= 0 || dot == localName.Length - 1 || localName.IndexOf('.', dot + 1) >= 0)
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                source,
                $"Attached XAML member '{localName}' must be written as 'Owner.Property' or 'prefix:Owner.Property'.");
            return false;
        }

        var ownerName = localName.Substring(0, dot);
        var propertyName = localName.Substring(dot + 1);
        var namespaceName = source switch
        {
            XAttribute attribute => attribute.Name.NamespaceName,
            XElement element => element.Name.NamespaceName,
            _ => string.Empty,
        };

        var clrNamespace = GetClrNamespace(namespaceName);
        var ownerType = clrNamespace is not null
            ? _compilation.GetTypeByMetadataName(clrNamespace + "." + ownerName)
            : ResolveVisualAdapterType(ownerName, source);
        if (ownerType is null)
        {
            Report(Diagnostics.UnknownType, source, ownerName);
            return false;
        }

        if (!TryGetAttachedPropertyReference(ownerType, propertyName, out dependencyProperty, out valueType))
        {
            Report(Diagnostics.UnknownAttachedProperty, source, ownerType.Name, propertyName);
            return false;
        }

        return true;
    }

    private void EmitVisualAttachedValue(
        XObject source,
        string targetExpression,
        string dependencyProperty,
        ITypeSymbol? valueType,
        string rawValue)
    {
        if (TryParseMarkup(rawValue, out var extension, out var arguments, out var positional))
        {
            switch (extension)
            {
                case "x:Null":
                case "Null":
                    _current.Line($"{targetExpression}.SetValue({dependencyProperty}, null);");
                    return;

                case "Binding":
                case "TemplateBinding":
                    var bindingExpression = BuildBindingExpression(
                        source,
                        valueType,
                        arguments,
                        positional,
                        templateBinding: extension == "TemplateBinding",
                        allowTwoWay: true);
                    if (bindingExpression is not null)
                    {
                        _current.Line(
                            $"{SyntaxHelpers.Fqn("VisualBindingOperations")}.Bind({targetExpression}, {dependencyProperty}, {bindingExpression});");
                    }

                    return;

                case "StaticResource":
                    var staticKey = arguments.TryGetValue("Key", out var explicitStaticKey) ? explicitStaticKey : positional;
                    if (string.IsNullOrEmpty(staticKey))
                    {
                        Report(Diagnostics.UnsupportedResource, source, "A StaticResource reference needs a key.");
                        return;
                    }

                    var staticType = valueType is null ? "object" : TypeName(valueType);
                    _current.Line(
                        $"{VisualFqn("VisualResourceLookup")}.ApplyStatic<{staticType}>({targetExpression}, {SyntaxHelpers.Quote(staticKey!)}, "
                        + $"__v => {targetExpression}.SetValue({dependencyProperty}, __v), {dependencyProperty});");
                    return;

                case "DynamicResource":
                case "x:DynamicResource":
                    var dynamicKey = arguments.TryGetValue("Key", out var explicitDynamicKey) ? explicitDynamicKey : positional;
                    if (string.IsNullOrEmpty(dynamicKey))
                    {
                        Report(Diagnostics.UnsupportedResource, source, "A DynamicResource reference needs a key.");
                        return;
                    }

                    var dynamicType = valueType is null ? "object" : TypeName(valueType);
                    _current.Line(
                        $"{VisualFqn("VisualResourceLookup")}.BindDynamic<{dynamicType}>({targetExpression}, {SyntaxHelpers.Quote(dynamicKey!)}, "
                        + $"__v => {targetExpression}.SetValue({dependencyProperty}, __v), "
                        + $"() => {targetExpression}.ClearValue({dependencyProperty}), {dependencyProperty});");
                    return;

                case "x:Static":
                    var staticExpression = CreateStaticExpression(
                        source,
                        positional ?? (arguments.TryGetValue("Member", out var member) ? member : null));
                    if (staticExpression is not null)
                    {
                        _current.Line($"{targetExpression}.SetValue({dependencyProperty}, {staticExpression});");
                    }

                    return;

                default:
                    Report(
                        Diagnostics.UnsupportedConstruct,
                        source,
                        $"Markup extension '{extension}' is not supported on a visual attached property.");
                    return;
            }
        }

        var valueExpression = valueType is null
            ? $"{SyntaxHelpers.Fqn("XamlRuntime")}.ConvertValue({SyntaxHelpers.Quote(UnescapeMarkup(rawValue))}, {dependencyProperty}.PropertyType)"
            : CreateLiteralExpression(valueType, rawValue, source);
        if (valueExpression is null)
        {
            return;
        }

        _current.Line($"{targetExpression}.SetValue({dependencyProperty}, {valueExpression});");
    }

    private static string UnescapeMarkup(string value)
        => value.StartsWith("{}", StringComparison.Ordinal) ? value.Substring(2) : value;

    private void EmitCustomActionProperty(string actionVariable, IPropertySymbol property, XAttribute attribute)
    {
        var raw = attribute.Value;
        if (TryParseMarkup(raw, out var extension, out var arguments, out var positional))
        {
            if (extension is "x:Null" or "Null")
            {
                var isNullable = property.Type is INamedTypeSymbol
                {
                    OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
                };

                if (property.Type.IsValueType && !isNullable)
                {
                    Report(Diagnostics.UnsupportedValue, attribute, raw, property.Type.ToDisplayString());
                    return;
                }

                _current.Line($"{actionVariable}.{property.Name} = null;");
                return;
            }

            if (extension == "StaticResource")
            {
                var key = arguments.TryGetValue("Key", out var explicitKey) ? explicitKey : positional;
                if (string.IsNullOrEmpty(key))
                {
                    Report(Diagnostics.UnsupportedResource, attribute, "A StaticResource reference needs a key.");
                    return;
                }

                _current.Line(
                    $"{actionVariable}.{property.Name} = {ResourceGet(TypeName(property.Type), key)};");
                return;
            }

            if (extension is "DynamicResource" or "x:DynamicResource")
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    attribute,
                    $"A DynamicResource reference cannot be applied to the trigger action property "
                    + $"'{property.ContainingType.Name}.{property.Name}'; it needs a dependency property.");
                return;
            }

            Report(
                Diagnostics.UnsupportedConstruct,
                attribute,
                $"Markup extension '{extension}' is not supported on a trigger action property.");
            return;
        }

        if (!LiteralFactory.TryCreate(property.Type, raw, _nullableAware, out var valueExpression, out _))
        {
            Report(Diagnostics.UnsupportedValue, attribute, raw, property.Type.ToDisplayString());
            valueExpression = NullForgiven(
                $"({TypeName(property.Type)}){SyntaxHelpers.Fqn("XamlRuntime")}.ConvertValue({SyntaxHelpers.Quote(raw)}, typeof({RuntimeTypeName(property.Type)}))");
        }

        _current.Line($"{actionVariable}.{property.Name} = {valueExpression};");
    }

    private static bool HasPublicParameterlessConstructor(INamedTypeSymbol type)
        => type.InstanceConstructors.Any(
            constructor => constructor.Parameters.Length == 0
                && constructor.DeclaredAccessibility == Accessibility.Public);

    private static bool TryMapEase(string value, out string expression)
    {
        var normalized = value
            .Replace(".", string.Empty)
            .Replace("-", string.Empty)
            .Replace(" ", string.Empty)
            .ToLowerInvariant();

        if (normalized is "linear" or "default" or "none")
        {
            expression = "global::Easel.Animation.Eases.Default";
            return true;
        }

        var families = new (string Key, string Name)[]
        {
            ("sine", "Sine"),
            ("quad", "Quad"),
            ("cubic", "Cubic"),
            ("quart", "Quart"),
            ("quint", "Quint"),
            ("expo", "Expo"),
            ("circ", "Circ"),
            ("back", "Back"),
            ("elastic", "Elastic"),
            ("bounce", "Bounce"),
        };

        foreach (var family in families)
        {
            if (normalized == family.Key + "in")
            {
                expression = $"global::Easel.Animation.Eases.{family.Name}.In";
                return true;
            }

            if (normalized == family.Key + "out")
            {
                expression = $"global::Easel.Animation.Eases.{family.Name}.Out";
                return true;
            }

            if (normalized == family.Key + "inout")
            {
                expression = $"global::Easel.Animation.Eases.{family.Name}.InOut";
                return true;
            }
        }

        expression = string.Empty;
        return false;
    }

    private static string ChildMemberName(XElement element)
    {
        var name = element.Name.LocalName;
        var dot = name.LastIndexOf('.');
        return dot >= 0 ? name.Substring(dot + 1) : name;
    }

    private static IFieldSymbol? FindStaticField(ITypeSymbol type, string name, string fieldTypeMetadataName)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            var field = current.GetMembers(name)
                .OfType<IFieldSymbol>()
                .FirstOrDefault(candidate => candidate.IsStatic && candidate.Type.ToDisplayString() == fieldTypeMetadataName);

            if (field is not null)
            {
                return field;
            }
        }

        return null;
    }

    private static IMethodSymbol? FindStaticMethod(ITypeSymbol type, string name, int parameterCount)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            var method = current.GetMembers(name)
                .OfType<IMethodSymbol>()
                .FirstOrDefault(candidate => candidate.IsStatic && candidate.Parameters.Length == parameterCount);

            if (method is not null)
            {
                return method;
            }
        }

        return null;
    }

    private static bool TryGetAttachedAttributeName(IMethodSymbol method, out string name)
    {
        foreach (var attribute in method.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() != "Easel.XamlAttachedPropertyAttribute")
            {
                continue;
            }

            SyntaxHelpers.TryGetAttributeName(
                attribute,
                method.Name.Length > 3 ? method.Name.Substring(3) : method.Name,
                out name);
            return true;
        }

        name = string.Empty;
        return false;
    }

    private bool TryGetAttachedPropertyReference(
        ITypeSymbol ownerType,
        string propertyName,
        out string dependencyProperty,
        out ITypeSymbol? valueType)
    {
        valueType = null;

        var getter = FindStaticMethod(ownerType, "Get" + propertyName, parameterCount: 1);
        var setter = FindStaticMethod(ownerType, "Set" + propertyName, parameterCount: 2);

        if (getter is null && setter is null)
        {
            // The accessors need not be named Get{Property}/Set{Property}: [XamlAttachedProperty("Column")]
            // may sit on GetGridColumn/SetGridColumn.
            foreach (var method in ownerType.GetMembers().OfType<IMethodSymbol>())
            {
                if (!method.IsStatic
                    || !TryGetAttachedAttributeName(method, out var declaredName)
                    || declaredName != propertyName)
                {
                    continue;
                }

                if (!method.ReturnsVoid && method.Parameters.Length == 1 && getter is null)
                {
                    getter = method;
                }
                else if (method.ReturnsVoid && method.Parameters.Length == 2 && setter is null)
                {
                    setter = method;
                }
            }
        }

        if (getter is not null)
        {
            valueType = getter.ReturnType;
        }
        else if (setter is not null)
        {
            valueType = setter.Parameters[1].Type;
        }

        var field = FindStaticField(ownerType, propertyName + "Property", SyntaxHelpers.DependencyPropertyMetadataName);
        if (field is not null)
        {
            dependencyProperty = $"{TypeName(ownerType)}.{field.Name}";
            return true;
        }

        // [XamlAttachedProperty] accessors are partial; their generated {Property}Property field is not part of the
        // compilation this generator sees, so resolve it from the runtime registry instead.
        if (getter is not null || setter is not null)
        {
            dependencyProperty =
                $"{SyntaxHelpers.Fqn("XamlRuntime")}.RequireAttached(typeof({TypeName(ownerType)}), {SyntaxHelpers.Quote(propertyName)})";
            return true;
        }

        dependencyProperty = string.Empty;
        return false;
    }

    private void EmitEvent(XObject source, string targetExpression, IEventSymbol eventSymbol, string handler)
    {
        var methods = FindHandlerMethods(_owner, handler);
        if (methods.Count == 0)
        {
            Report(Diagnostics.MissingEventHandler, source, handler, _owner.Name);
            return;
        }

        if (methods.Count > 1)
        {
            Report(Diagnostics.AmbiguousEventHandler, source, handler, _owner.Name);
            return;
        }

        var invoke = eventSymbol.Type.GetMembers("Invoke").OfType<IMethodSymbol>().FirstOrDefault();
        if (invoke is not null
            && !ValidateEventHandlerSignature(source, methods[0], invoke, eventSymbol.Name, handler))
        {
            return;
        }

        _current.Line($"{targetExpression}.{eventSymbol.Name} += this.{handler};");
    }

    private bool ValidateEventHandlerSignature(
        XObject source,
        IMethodSymbol method,
        IMethodSymbol invoke,
        string eventName,
        string handlerName)
    {
        if (method.ReturnsVoid && method.Parameters.Length == invoke.Parameters.Length)
        {
            var valid = true;
            for (var index = 0; index < invoke.Parameters.Length; index++)
            {
                var handlerParameter = method.Parameters[index];
                var eventParameter = invoke.Parameters[index];
                if (handlerParameter.RefKind != RefKind.None
                    || eventParameter.RefKind != RefKind.None
                    || !AcceptsType(handlerParameter.Type, eventParameter.Type))
                {
                    valid = false;
                    break;
                }
            }

            if (valid)
            {
                return true;
            }
        }

        Report(Diagnostics.InvalidEventHandlerSignature, source, handlerName, eventName);
        return false;
    }

    private static bool AcceptsType(ITypeSymbol handlerType, ITypeSymbol valueType)
    {
        if (SymbolEqualityComparer.Default.Equals(handlerType, valueType))
        {
            return true;
        }

        if (handlerType.SpecialType == SpecialType.System_Object)
        {
            return true;
        }

        for (var current = valueType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(handlerType, current))
            {
                return true;
            }
        }

        return false;
    }

    private static List<IMethodSymbol> FindHandlerMethods(ITypeSymbol type, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            var methods = current.GetMembers(name).OfType<IMethodSymbol>().ToList();
            if (methods.Count > 0)
            {
                return methods;
            }
        }

        return [];
    }

    private void EmitPropertyElement(
        XElement propertyElement,
        ITypeSymbol ownerType,
        string ownerExpression,
        bool windowRoot = false)
    {
        var fullName = propertyElement.Name.LocalName;
        var dot = fullName.LastIndexOf('.');
        var memberName = dot >= 0 ? fullName.Substring(dot + 1) : fullName;
        if (windowRoot)
        {
            memberName = MapWindowDipProperty(memberName);
        }

        var prefixOwner = dot > 0 ? fullName.Substring(0, dot) : null;
        var isVisual = IsVisualElement(ownerType);

        if (memberName == "Resources")
        {
            EmitResources(propertyElement, ownerExpression, ownerType);
            return;
        }

        if (isVisual && memberName == "Template")
        {
            var templateElement = propertyElement.Elements()
                .FirstOrDefault(child => ChildMemberName(child) is "ControlTemplate" or "VisualControlTemplate");
            if (templateElement is not null)
            {
                var template = EmitVisualControlTemplate(templateElement, key: null);
                if (template is not null)
                {
                    _current.Line($"{ownerExpression}.Template = {template};");
                }

                return;
            }
        }

        // DataTemplate 属性元素没有公共无参构造，不能走通用 EmitXamlObject；ItemTemplate 与 ContentTemplate
        // 都把它编成一个返回 VisualElement 的私有工厂，与模板资源同形。只有属性确实是 DataTemplate 时才接管。
        var templateProperty = isVisual && memberName is ("ItemTemplate" or "ContentTemplate")
            ? FindProperty(ownerType, memberName)
            : null;
        if (templateProperty?.Type.Name == "DataTemplate")
        {
            var templateElement = propertyElement.Elements()
                .FirstOrDefault(child => ChildMemberName(child) == "DataTemplate");
            if (templateElement is not null)
            {
                EmitVisualTemplateProperty(templateElement, ownerExpression, memberName);
                return;
            }
        }

        // ItemsPanelTemplate 同样没有公共无参构造：把内层的面板编成工厂再交给模板对象。
        var itemsPanelProperty = isVisual && memberName == "ItemsPanel"
            ? FindProperty(ownerType, memberName)
            : null;
        if (itemsPanelProperty?.Type.Name == "ItemsPanelTemplate")
        {
            EmitVisualItemsPanelTemplate(propertyElement, ownerExpression, memberName);
            return;
        }

        if (memberName == "Controls")
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                propertyElement,
                "A visual element adds children with 'Add'; a Controls property element is not supported.");
            return;
        }

        if (memberName == "Triggers")
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                propertyElement,
                "A visual element has no Triggers collection; declare triggers inside a Style or a ControlTemplate.");
            return;
        }

        var property = FindProperty(ownerType, memberName);
        if (property is null)
        {
            // S4：<Grid.Row>1</Grid.Row> 这类属性元素指向附加属性，不是元素自身的成员。
            if (isVisual
                && prefixOwner is not null
                && TryResolveVisualAttachedProperty(fullName, propertyElement, out var attachedProperty, out var attachedValueType))
            {
                EmitPropertyElementAttachedValue(propertyElement, ownerExpression, attachedProperty, attachedValueType);
                return;
            }

            Report(Diagnostics.UnknownMember, propertyElement, ownerType.Name, memberName);
            return;
        }

        if (property.SetMethod is null && !IsCollection(property.Type))
        {
            Report(Diagnostics.UnsupportedConstruct, propertyElement, $"'{property.Name}' is read-only in XAML.");
            return;
        }

        if (IsCollection(property.Type) && propertyElement.Elements().Any())
        {
            foreach (var child in propertyElement.Elements())
            {
                if (IsPropertyElement(child))
                {
                    continue;
                }

                var childType = ResolveElementType(child);
                if (childType is null)
                {
                    if (!IsReported(child))
                    {
                        Report(Diagnostics.UnknownType, child, child.Name.LocalName);
                    }

                    continue;
                }

                // 元素级过渡：Transition 的 Property 指向拥有者元素的 DP，不能走通用属性转换。
                if (property.Name == "Transitions" && childType.ToDisplayString() == "Easel.Visuals.Transition")
                {
                    EmitVisualTransition(child, ownerType, property.Name, ownerExpression);
                    continue;
                }

                var childExpression = EmitXamlObject(child, childType);
                if (childExpression is not null)
                {
                    _current.Line($"{ownerExpression}.{property.Name}.Add({childExpression});");
                }
            }

            return;
        }

        var content = propertyElement.Elements().FirstOrDefault(child => !IsPropertyElement(child));
        if (content is not null)
        {
            var contentType = ResolveElementType(content);
            if (contentType is null)
            {
                if (!IsReported(content))
                {
                    Report(Diagnostics.UnknownType, content, content.Name.LocalName);
                }

                return;
            }

            var contentExpression = EmitXamlObject(content, contentType);
            if (contentExpression is not null)
            {
                _current.Line($"{ownerExpression}.{property.Name} = {contentExpression};");
            }

            return;
        }

        var literal = CreateLiteralExpression(property.Type, propertyElement.Value, propertyElement);
        if (literal is not null)
        {
            _current.Line($"{ownerExpression}.{property.Name} = {literal};");
        }
    }

    // 附加属性属性元素的值：子元素按对象生成，纯文本按 DP 值类型或标记扩展处理。
    private void EmitPropertyElementAttachedValue(
        XElement propertyElement,
        string ownerExpression,
        string dependencyProperty,
        ITypeSymbol? valueType)
    {
        var content = propertyElement.Elements().FirstOrDefault(child => !IsPropertyElement(child));
        if (content is not null)
        {
            var contentType = ResolveElementType(content);
            if (contentType is null)
            {
                if (!IsReported(content))
                {
                    Report(Diagnostics.UnknownType, content, content.Name.LocalName);
                }

                return;
            }

            var contentExpression = EmitXamlObject(content, contentType);
            if (contentExpression is not null)
            {
                _current.Line($"{ownerExpression}.SetValue({dependencyProperty}, {contentExpression});");
            }

            return;
        }

        EmitVisualAttachedValue(propertyElement, ownerExpression, dependencyProperty, valueType, propertyElement.Value);
    }

    // 元素级过渡描述符：Property 解析到拥有者元素的 DP，Duration / Ease 缺省时沿用描述符默认值。
    private void EmitVisualTransition(
        XElement transition,
        ITypeSymbol ownerType,
        string collectionName,
        string ownerExpression)
    {
        if (!TryResolveVisualProperty(transition, ownerType, out var property))
        {
            return;
        }

        if (!TryGetDependencyPropertyReference(property, out var dependencyProperty))
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                transition,
                $"'{property.Name}' is not a dependency property and cannot drive a transition.");
            return;
        }

        var initializer = $"Property = {dependencyProperty}";

        var durationAttribute = transition.Attribute("Duration");
        if (durationAttribute is not null)
        {
            if (!TimeSpan.TryParse(durationAttribute.Value, CultureInfo.InvariantCulture, out _))
            {
                Report(Diagnostics.UnsupportedValue, durationAttribute, durationAttribute.Value, "System.TimeSpan");
                return;
            }

            initializer +=
                $", Duration = global::System.TimeSpan.Parse({SyntaxHelpers.Quote(durationAttribute.Value)}, global::System.Globalization.CultureInfo.InvariantCulture)";
        }

        var easeAttribute = transition.Attribute("Ease");
        if (easeAttribute is not null)
        {
            if (!TryMapEase(easeAttribute.Value, out var ease))
            {
                Report(Diagnostics.UnsupportedValue, easeAttribute, easeAttribute.Value, "Ease");
                return;
            }

            initializer += $", Ease = {ease}";
        }

        _current.Line(
            $"{ownerExpression}.{collectionName}.Add(new {VisualFqn("Transition")} {{ {initializer} }});");
    }

    private void EmitResources(XElement propertyElement, string ownerExpression, ITypeSymbol ownerType)
    {
        if (IsVisualElement(ownerType) || IsWindow(ownerType))
        {
            EmitVisualResources(propertyElement, ownerExpression, ownerType);
            return;
        }

        // 视觉后端是唯一的 XAML 后端：非视觉对象没有资源字典。
        Report(
            Diagnostics.UnsupportedResource,
            propertyElement,
            $"'{ownerType.Name}' is not a visual element and cannot own resources.");
    }

    // 视觉资源字典与 HWND 版同形，但资源类型是 VisualStyle / VisualControlTemplate；键仍走 x:Key。
    private void EmitVisualResources(XElement propertyElement, string ownerExpression, ITypeSymbol ownerType)
    {
        var deferred = new List<string>();
        foreach (var resource in FlattenResources(propertyElement))
        {
            if (ChildMemberName(resource) == "MergedDictionaries")
            {
                EmitMergedDictionaries(resource, $"{ownerExpression}.Resources");
                continue;
            }

            var key = resource.Attribute(XName.Get("Key", SyntaxHelpers.XamlNamespace))?.Value;
            var localName = resource.Name.LocalName;

            if (localName is "Style" or "VisualStyle")
            {
                EmitVisualStyleResource(resource, key, ownerExpression, deferred);
                continue;
            }

            if (localName is "ControlTemplate" or "VisualControlTemplate")
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    Report(
                        Diagnostics.UnsupportedResource,
                        resource,
                        "Every visual ControlTemplate resource needs an x:Key.");
                    continue;
                }

                var template = EmitVisualControlTemplate(resource, key);
                if (template is not null)
                {
                    _current.Line($"{ownerExpression}.Resources[{SyntaxHelpers.Quote(key!)}] = {template};");
                }

                continue;
            }

            if (localName == "DataTemplate")
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    Report(Diagnostics.UnsupportedResource, resource, "Every visual DataTemplate resource needs an x:Key.");
                    continue;
                }

                var template = EmitVisualDataTemplateResource(resource, key!);
                if (template is not null)
                {
                    _current.Line($"{ownerExpression}.Resources[{SyntaxHelpers.Quote(key!)}] = {template};");
                }

                continue;
            }

            if (localName == "ItemsPanelTemplate")
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    Report(Diagnostics.UnsupportedResource, resource, "Every ItemsPanelTemplate resource needs an x:Key.");
                    continue;
                }

                var panelTemplate = EmitVisualItemsPanelTemplateResource(resource, key!);
                if (panelTemplate is not null)
                {
                    _current.Line($"{ownerExpression}.Resources[{SyntaxHelpers.Quote(key!)}] = {panelTemplate};");
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                Report(Diagnostics.UnsupportedResource, resource, "Every visual resource needs an x:Key.");
                continue;
            }

            if (!TryCreateResourceExpression(resource, out var expression))
            {
                continue;
            }

            _current.Line($"{ownerExpression}.Resources[{SyntaxHelpers.Quote(key!)}] = {expression};");
        }

        foreach (var line in deferred)
        {
            _current.Line(line);
        }
    }

    private void EmitVisualStyleResource(
        XElement styleElement,
        string? key,
        string ownerExpression,
        List<string> deferred)
    {
        ITypeSymbol? targetType = null;
        var targetTypeAttribute = styleElement.Attribute("TargetType");
        if (targetTypeAttribute is not null)
        {
            targetType = ResolveVisualTypeReference(targetTypeAttribute.Value, styleElement);
            if (targetType is null)
            {
                return;
            }
        }
        else if (string.IsNullOrWhiteSpace(key))
        {
            Report(
                Diagnostics.InvalidStyleTargetType,
                styleElement,
                "An implicit visual style needs a TargetType.");
            return;
        }

        var styleVariable = NextVariable();
        _current.Line($"var {styleVariable} = new {VisualFqn("VisualStyle")}();");
        if (targetType is not null)
        {
            _current.Line($"{styleVariable}.TargetType = typeof({TypeName(targetType)});");
        }

        var basedOn = styleElement.Attribute("BasedOn");
        if (basedOn is not null)
        {
            if (TryReadStaticResourceKey(basedOn.Value, out var baseKey))
            {
                deferred.Add(
                    $"{styleVariable}.BasedOn = {ResourceGet(VisualFqn("VisualStyle"), baseKey, ownerExpression)};");
            }
            else
            {
                Report(Diagnostics.UnsupportedConstruct, basedOn, "BasedOn needs a {StaticResource Key}.");
            }
        }

        var previousAnchor = _resourceAnchor;
        _resourceAnchor = ownerExpression;
        try
        {
            foreach (var child in styleElement.Elements())
            {
                switch (ChildMemberName(child))
                {
                    case "Setters":
                        EmitVisualSetters(child, targetType, styleVariable);
                        break;
                    case "Triggers":
                        EmitVisualTriggers(child, targetType, styleVariable);
                        break;
                    case "Template":
                        EmitVisualStyleTemplate(child, targetType, styleVariable);
                        break;
                    case "Setter":
                    case "VisualSetter":
                        // WPF 允许 <Style><Setter/></Style>：Setters 是 Style 的默认内容属性。
                        EmitVisualSetter(child, targetType, styleVariable);
                        break;
                    case "Trigger":
                    case "VisualTrigger":
                        EmitVisualTrigger(child, targetType, styleVariable);
                        break;
                    default:
                        Report(
                            Diagnostics.UnsupportedConstruct,
                            child,
                            $"'{child.Name.LocalName}' is not a supported Style member.");
                        break;
                }
            }
        }
        finally
        {
            _resourceAnchor = previousAnchor;
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            if (_ownerIsResourceDictionary)
            {
                if (targetType is null)
                {
                    Report(Diagnostics.InvalidStyleTargetType, styleElement, "An implicit style needs a TargetType.");
                    return;
                }

                _current.Line($"{ownerExpression}[typeof({TypeName(targetType)})] = {styleVariable};");
            }
            else
            {
                _current.Line($"{ownerExpression}.Styles.Add({styleVariable});");
            }
        }
        else if (_ownerIsResourceDictionary)
        {
            _current.Line($"{ownerExpression}[{SyntaxHelpers.Quote(key!)}] = {styleVariable};");
        }
        else
        {
            _current.Line($"{ownerExpression}.Resources[{SyntaxHelpers.Quote(key!)}] = {styleVariable};");
        }
    }

    private ITypeSymbol? ResolveVisualTypeReference(string rawValue, XElement context)
    {
        var text = rawValue.Trim();
        if (TryParseMarkup(text, out var extension, out var arguments, out var positional))
        {
            if (extension is not ("x:Type" or "Type"))
            {
                Report(Diagnostics.UnsupportedValue, context, text, "Type");
                return null;
            }

            text = arguments.TryGetValue("TypeName", out var explicitType) ? explicitType : positional ?? string.Empty;
        }

        var resolved = ResolveTypeReference(text, context);
        if (resolved is not null && IsVisualElement(resolved))
        {
            return resolved;
        }

        // 视觉类型来自 .Visuals.Controls（控件）或 .Visuals（样式/模板/辅助类型）；不带前缀时先按这两处找。
        var name = text.Contains(':') ? text.Substring(text.IndexOf(':') + 1) : text;
        var direct = _compilation.GetTypeByMetadataName("Easel.Visuals.Controls." + name)
            ?? _compilation.GetTypeByMetadataName("Easel.Visuals." + name);
        if (direct is not null && IsVisualElement(direct))
        {
            return direct;
        }

        Report(Diagnostics.InvalidStyleTargetType, context, $"'{text}' is not a visual element type.");
        return null;
    }

    private void EmitVisualSetters(XElement settersElement, ITypeSymbol? targetType, string ownerVariable)
    {
        foreach (var setterElement in settersElement.Elements())
        {
            if (ChildMemberName(setterElement) is not ("Setter" or "VisualSetter"))
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    setterElement,
                    "The Setters collection only accepts Setter elements.");
                continue;
            }

            EmitVisualSetter(setterElement, targetType, ownerVariable);
        }
    }

    private void EmitVisualSetter(XElement setterElement, ITypeSymbol? targetType, string ownerVariable)
    {
        if (!TryResolveVisualProperty(setterElement, targetType, out var property))
        {
            return;
        }

        if (!TryGetDependencyPropertyReference(property, out var dependencyProperty))
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                setterElement,
                $"'{property.Name}' is not a dependency property and cannot be styled on the visual backend.");
            return;
        }

        var initializer = string.Empty;
        var targetName = setterElement.Attribute("TargetName")?.Value;
        if (!string.IsNullOrWhiteSpace(targetName))
        {
            // WPF 形状：TargetName 在 Setter 上，指向模板部件。
            initializer = $"TargetName = {SyntaxHelpers.Quote(targetName!)}, ";
        }

        var valueAttribute = setterElement.Attribute("Value");
        string? assignment;
        if (valueAttribute is null)
        {
            assignment = "Value = null";
        }
        else if (TryParseMarkup(valueAttribute.Value, out var extension, out var arguments, out var positional))
        {
            switch (extension)
            {
                case "x:Null":
                case "Null":
                    assignment = "Value = null";
                    break;

                case "Binding":
                case "TemplateBinding":
                    var bindingExpression = BuildBindingExpression(
                        valueAttribute,
                        property.Type,
                        arguments,
                        positional,
                        templateBinding: extension == "TemplateBinding",
                        allowTwoWay: true,
                        isDataContextTarget: IsDataContextProperty(property));
                    if (bindingExpression is null)
                    {
                        return;
                    }

                    assignment = $"Binding = {bindingExpression}";
                    break;

                case "StaticResource":
                    var staticKey = arguments.TryGetValue("Key", out var explicitKey) ? explicitKey : positional;
                    if (string.IsNullOrEmpty(staticKey))
                    {
                        Report(Diagnostics.UnsupportedResource, valueAttribute, "A StaticResource reference needs a key.");
                        return;
                    }

                    // The setter writes a dependency property; keep the resource's own type and let SetValue
                    // convert it to the DP type (a Brush resource can back a Color accessor such as Foreground).
                    assignment = $"Value = {ResourceGet("object", staticKey)}";
                    break;

                case "x:Static":
                    var staticExpression = CreateStaticExpression(
                        valueAttribute,
                        positional ?? (arguments.TryGetValue("Member", out var member) ? member : null));
                    if (staticExpression is null)
                    {
                        return;
                    }

                    assignment = $"Value = {staticExpression}";
                    break;

                case "DynamicResource":
                case "x:DynamicResource":
                    Report(
                        Diagnostics.UnsupportedConstruct,
                        valueAttribute,
                        "A DynamicResource value in a visual setter is not supported; the setter value is resolved once when the style is declared.");
                    return;

                default:
                    Report(
                        Diagnostics.UnsupportedConstruct,
                        valueAttribute,
                        $"Markup extension '{extension}' is not supported in a visual setter value.");
                    return;
            }
        }
        else
        {
            var literal = CreateLiteralExpression(property.Type, valueAttribute.Value, valueAttribute);
            if (literal is null)
            {
                return;
            }

            assignment = $"Value = {literal}";
        }

        _current.Line(
            $"{ownerVariable}.Setters.Add(new {VisualFqn("VisualSetter")}({dependencyProperty}) {{ {initializer}{assignment} }});");
    }

    private string? CreateVisualSetterValue(XAttribute valueAttribute, IPropertySymbol property)
    {
        if (TryParseMarkup(valueAttribute.Value, out var extension, out var arguments, out var positional))
        {
            switch (extension)
            {
                case "x:Null":
                case "Null":
                    return "null";

                case "x:Static":
                    return CreateStaticExpression(
                        valueAttribute,
                        positional ?? (arguments.TryGetValue("Member", out var member) ? member : null));

                case "StaticResource":
                    var staticKey = arguments.TryGetValue("Key", out var explicitKey) ? explicitKey : positional;
                    if (string.IsNullOrEmpty(staticKey))
                    {
                        Report(Diagnostics.UnsupportedResource, valueAttribute, "A StaticResource reference needs a key.");
                        return null;
                    }

                    // 与样式 setter 同一条解析：资源保持自身类型，交给 SetValue / 动作按属性类型转换。
                    // 动作在 InitializeComponent 里构造，此时合并字典（主题、渐变）已经就位。
                    return ResourceGet("object", staticKey);

                default:
                    Report(
                        Diagnostics.UnsupportedConstruct,
                        valueAttribute,
                        $"Markup extension '{extension}' is not supported in a visual setter value.");
                    return null;
            }
        }

        return CreateLiteralExpression(property.Type, valueAttribute.Value, valueAttribute);
    }

    private bool TryResolveVisualProperty(
        XElement element,
        ITypeSymbol? targetType,
        out IPropertySymbol property)
    {
        property = null!;
        var raw = element.Attribute("Property")?.Value;
        if (raw is null || string.IsNullOrWhiteSpace(raw))
        {
            Report(Diagnostics.UnsupportedConstruct, element, "A visual setter or trigger needs a Property.");
            return false;
        }

        var text = raw.Trim();
        var ownerType = targetType;
        var memberName = text;
        var dot = text.LastIndexOf('.');
        if (dot > 0)
        {
            ownerType = ResolveVisualTypeReference(text.Substring(0, dot), element);
            if (ownerType is null)
            {
                return false;
            }

            memberName = text.Substring(dot + 1);
        }

        if (ownerType is null)
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                element,
                "A property name needs a style TargetType, or write it as 'Owner.Property'.");
            return false;
        }

        var resolved = FindProperty(ownerType, memberName);
        if (resolved is null)
        {
            Report(Diagnostics.UnknownMember, element, ownerType.Name, memberName);
            return false;
        }

        property = resolved;
        return true;
    }

    private void EmitVisualTriggers(XElement triggersElement, ITypeSymbol? targetType, string ownerVariable)
    {
        foreach (var triggerElement in triggersElement.Elements())
        {
            switch (ChildMemberName(triggerElement))
            {
                case "Trigger":
                case "VisualTrigger":
                    EmitVisualTrigger(triggerElement, targetType, ownerVariable);
                    break;

                case "DataTrigger":
                case "MultiTrigger":
                    Report(
                        Diagnostics.UnsupportedConstruct,
                        triggerElement,
                        $"{triggerElement.Name.LocalName} is not supported on the visual backend; "
                        + "VisualTrigger compares one dependency property of the styled element and DataTrigger/MultiTrigger need a data-context trigger engine.");
                    break;

                default:
                    Report(
                        Diagnostics.UnsupportedConstruct,
                        triggerElement,
                        $"'{triggerElement.Name.LocalName}' is not a supported trigger element.");
                    break;
            }
        }
    }

    private void EmitVisualTrigger(XElement triggerElement, ITypeSymbol? targetType, string ownerVariable)
    {
        if (!TryResolveVisualProperty(triggerElement, targetType, out var property))
        {
            return;
        }

        if (!TryGetDependencyPropertyReference(property, out var dependencyProperty))
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                triggerElement,
                $"'{property.Name}' is not a dependency property and cannot drive a visual trigger.");
            return;
        }

        var valueExpression = "null";
        var valueAttribute = triggerElement.Attribute("Value");
        if (valueAttribute is not null)
        {
            valueExpression = CreateVisualSetterValue(valueAttribute, property);
            if (valueExpression is null)
            {
                return;
            }
        }

        // 触发器级 TargetName 保留为整个触发器的默认目标；每条 Setter 自己的 TargetName 优先。
        var targetName = triggerElement.Attribute("TargetName")?.Value;
        var initializer = string.IsNullOrWhiteSpace(targetName)
            ? string.Empty
            : $" {{ TargetName = {SyntaxHelpers.Quote(targetName!)} }}";
        var triggerVariable = NextVariable();
        _current.Line(
            $"var {triggerVariable} = new {VisualFqn("VisualTrigger")}({dependencyProperty}, {valueExpression}){initializer};");

        foreach (var child in triggerElement.Elements())
        {
            switch (ChildMemberName(child))
            {
                case "Setters":
                    EmitVisualSetters(child, targetType, triggerVariable);
                    break;

                case "EnterAction":
                    EmitVisualTriggerAction(child, targetType, triggerVariable, isEnter: true);
                    break;

                case "ExitAction":
                    EmitVisualTriggerAction(child, targetType, triggerVariable, isEnter: false);
                    break;

                default:
                    Report(
                        Diagnostics.UnsupportedConstruct,
                        child,
                        $"'{child.Name.LocalName}' is not a supported visual trigger member.");
                    break;
            }
        }

        _current.Line($"{ownerVariable}.Triggers.Add({triggerVariable});");
    }

    private void EmitVisualTriggerAction(
        XElement actionElement,
        ITypeSymbol? targetType,
        string triggerVariable,
        bool isEnter)
    {
        var actions = actionElement.Elements().ToArray();
        if (actions.Length == 0)
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                actionElement,
                "An EnterAction or ExitAction needs at least one action element.");
            return;
        }

        var variables = new List<string>();
        foreach (var action in actions)
        {
            var variable = EmitVisualActionElement(action, targetType);
            if (variable is not null)
            {
                variables.Add(variable);
            }
        }

        if (variables.Count == 0)
        {
            return;
        }

        var member = isEnter ? "EnterAction" : "ExitAction";
        if (variables.Count == 1)
        {
            _current.Line($"{triggerVariable}.{member} = {variables[0]};");
            return;
        }

        var groupVariable = NextVariable();
        _current.Line($"var {groupVariable} = new {VisualFqn("TriggerActionGroup")}();");
        foreach (var variable in variables)
        {
            _current.Line($"{groupVariable}.Actions.Add({variable});");
        }

        _current.Line($"{triggerVariable}.{member} = {groupVariable};");
    }

    private string? EmitVisualActionElement(XElement action, ITypeSymbol? targetType)
    {
        switch (action.Name.LocalName)
        {
            case "TransitionAction":
                return EmitVisualTransitionAction(action, targetType);

            case "KeyFrameAnimation":
                return EmitVisualKeyFrameAnimation(action, targetType);

            case "TriggerActionGroup":
                return EmitVisualActionGroup(action, targetType);

            default:
                return EmitCustomVisualTriggerAction(action);
        }
    }

    private string? EmitVisualActionGroup(XElement groupElement, ITypeSymbol? targetType)
    {
        if (!groupElement.HasElements)
        {
            Report(Diagnostics.UnsupportedConstruct, groupElement, "A TriggerActionGroup needs at least one action.");
            return null;
        }

        var groupVariable = NextVariable();
        _current.Line($"var {groupVariable} = new {VisualFqn("TriggerActionGroup")}();");
        foreach (var child in groupElement.Elements())
        {
            var variable = EmitVisualActionElement(child, targetType);
            if (variable is not null)
            {
                _current.Line($"{groupVariable}.Actions.Add({variable});");
            }
        }

        return groupVariable;
    }

    private string? EmitVisualTransitionAction(XElement action, ITypeSymbol? targetType)
    {
        if (!TryResolveVisualProperty(action, targetType, out var property))
        {
            return null;
        }

        if (!TryGetDependencyPropertyReference(property, out var dependencyProperty))
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                action,
                $"'{property.Name}' is not a dependency property and cannot drive a visual action.");
            return null;
        }

        var toAttribute = action.Attribute("To");
        var toExpression = "null";
        if (toAttribute is not null)
        {
            toExpression = CreateVisualSetterValue(toAttribute, property);
            if (toExpression is null)
            {
                return null;
            }
        }

        var effectParts = CollectVisualEffectParts(action);
        if (effectParts is null)
        {
            return null;
        }

        var effect = effectParts.Count > 0
            ? $", Effect = new global::Easel.Animation.AnimationSpec {{ {string.Join(", ", effectParts)} }}"
            : string.Empty;

        var actionVariable = NextVariable();
        _current.Line(
            $"var {actionVariable} = new {VisualFqn("TransitionAction")} "
            + $"{{ Property = {dependencyProperty}, To = {toExpression}{effect} }};");
        return actionVariable;
    }

    private string? EmitVisualKeyFrameAnimation(XElement action, ITypeSymbol? targetType)
    {
        if (!TryResolveVisualProperty(action, targetType, out var property))
        {
            return null;
        }

        if (!TryGetDependencyPropertyReference(property, out var dependencyProperty))
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                action,
                $"'{property.Name}' is not a dependency property and cannot drive a visual action.");
            return null;
        }

        var effectParts = CollectVisualEffectParts(action);
        if (effectParts is null)
        {
            return null;
        }

        var frames = action.Elements().Where(child => child.Name.LocalName == "KeyFrame").ToArray();
        if (frames.Length == 0)
        {
            Report(Diagnostics.UnsupportedConstruct, action, "A KeyFrameAnimation needs at least one KeyFrame element.");
            return null;
        }

        var actionVariable = NextVariable();
        var initializer = $"Property = {dependencyProperty}";
        if (effectParts.Count > 0)
        {
            initializer += ", " + string.Join(", ", effectParts);
        }

        _current.Line($"var {actionVariable} = new {VisualFqn("KeyFrameAnimation")} {{ {initializer} }};");

        foreach (var frame in action.Elements())
        {
            if (frame.Name.LocalName != "KeyFrame")
            {
                Report(Diagnostics.UnsupportedConstruct, frame, "A KeyFrameAnimation accepts only KeyFrame children.");
                continue;
            }

            var offsetAttribute = frame.Attribute("Offset");
            if (offsetAttribute is null)
            {
                Report(Diagnostics.UnsupportedConstruct, frame, "A KeyFrame needs an Offset attribute.");
                continue;
            }

            if (!double.TryParse(offsetAttribute.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var offset))
            {
                Report(Diagnostics.UnsupportedValue, frame, offsetAttribute.Value, "System.Double");
                continue;
            }

            var valueAttribute = frame.Attribute("Value");
            if (valueAttribute is null)
            {
                Report(Diagnostics.UnsupportedConstruct, frame, "A KeyFrame needs a Value attribute.");
                continue;
            }

            var valueExpression = CreateVisualSetterValue(valueAttribute, property);
            if (valueExpression is null)
            {
                continue;
            }

            _current.Line(
                $"{actionVariable}.KeyFrames.Add(new {VisualFqn("KeyFrame")} "
                + $"{{ Offset = {offset.ToString("R", CultureInfo.InvariantCulture)}D, Value = {valueExpression} }});");
        }

        return actionVariable;
    }

    private List<string>? CollectVisualEffectParts(XElement action)
    {
        var parts = new List<string>();

        var durationAttribute = action.Attribute("Duration");
        if (durationAttribute is not null)
        {
            if (!TimeSpan.TryParse(durationAttribute.Value, CultureInfo.InvariantCulture, out _))
            {
                Report(Diagnostics.UnsupportedValue, durationAttribute, durationAttribute.Value, "System.TimeSpan");
                return null;
            }

            parts.Add(
                $"Duration = global::System.TimeSpan.Parse({SyntaxHelpers.Quote(durationAttribute.Value)}, global::System.Globalization.CultureInfo.InvariantCulture)");
        }

        var easeAttribute = action.Attribute("Ease");
        if (easeAttribute is not null)
        {
            if (TryMapEase(easeAttribute.Value, out var ease))
            {
                parts.Add($"Ease = {ease}");
            }
            else
            {
                Report(Diagnostics.UnsupportedValue, easeAttribute, easeAttribute.Value, "Ease");
            }
        }

        var loopAttribute = action.Attribute("LoopTime");
        if (loopAttribute is not null)
        {
            if (!int.TryParse(loopAttribute.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var loop))
            {
                Report(Diagnostics.UnsupportedValue, loopAttribute, loopAttribute.Value, "System.Int32");
                return null;
            }

            parts.Add($"LoopTime = {loop}");
        }

        var reverseAttribute = action.Attribute("IsAutoReverse");
        if (reverseAttribute is not null)
        {
            if (!bool.TryParse(reverseAttribute.Value, out var reverse))
            {
                Report(Diagnostics.UnsupportedValue, reverseAttribute, reverseAttribute.Value, "System.Boolean");
                return null;
            }

            parts.Add($"IsAutoReverse = {(reverse ? "true" : "false")}");
        }

        return parts;
    }

    private string? EmitCustomVisualTriggerAction(XElement action)
    {
        var type = ResolveElementType(action);
        if (type is null)
        {
            if (!IsReported(action))
            {
                Report(Diagnostics.UnknownType, action, action.Name.LocalName);
            }

            return null;
        }

        if (!SyntaxHelpers.DerivesFrom(type, "Easel.Visuals.VisualTriggerAction"))
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                action,
                $"'{type.Name}' does not derive from Easel.Visuals.VisualTriggerAction.");
            return null;
        }

        if (type is not INamedTypeSymbol namedType || namedType.IsGenericType)
        {
            Report(Diagnostics.UnsupportedConstruct, action, $"'{type.Name}' is not a usable trigger action type.");
            return null;
        }

        if (type.IsAbstract || !HasPublicParameterlessConstructor(namedType))
        {
            Report(Diagnostics.UnsupportedConstruct, action, $"'{type.Name}' needs a public parameterless constructor.");
            return null;
        }

        if (action.HasElements)
        {
            Report(Diagnostics.UnsupportedConstruct, action, "Nested content is not supported in a trigger action.");
            return null;
        }

        var actionVariable = NextVariable();
        _current.Line($"var {actionVariable} = new {TypeName(type)}();");

        foreach (var attribute in action.Attributes())
        {
            if (attribute.IsNamespaceDeclaration || attribute.Name.NamespaceName == SyntaxHelpers.XamlNamespace)
            {
                continue;
            }

            var name = attribute.Name.LocalName;
            if (name.IndexOf('.') >= 0)
            {
                Report(Diagnostics.UnsupportedConstruct, attribute, "Attached properties are not supported on a trigger action.");
                continue;
            }

            var property = FindProperty(type, name);
            if (property is null)
            {
                Report(Diagnostics.UnknownMember, attribute, type.Name, name);
                continue;
            }

            if (property.IsStatic
                || property.SetMethod is null
                || property.SetMethod.DeclaredAccessibility != Accessibility.Public)
            {
                Report(Diagnostics.UnsupportedConstruct, attribute, $"'{name}' is not a public writable instance property.");
                continue;
            }

            EmitCustomActionProperty(actionVariable, property, attribute);
        }

        return actionVariable;
    }

    private void EmitVisualStyleTemplate(XElement propertyElement, ITypeSymbol? targetType, string styleVariable)
    {
        var templateElement = propertyElement.Elements()
            .FirstOrDefault(child => ChildMemberName(child) is "ControlTemplate" or "VisualControlTemplate");
        if (templateElement is null)
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                propertyElement,
                "Style.Template needs one ControlTemplate element.");
            return;
        }

        var template = EmitVisualControlTemplate(templateElement, key: null, inheritedTargetType: targetType);
        if (template is not null)
        {
            _current.Line($"{styleVariable}.Template = {template};");
        }
    }

    private string? EmitVisualControlTemplate(
        XElement templateElement,
        string? key,
        ITypeSymbol? inheritedTargetType = null)
    {
        if (_templateDepth > 0)
        {
            Report(Diagnostics.UnsupportedConstruct, templateElement, "Nested visual ControlTemplates are not supported.");
            return null;
        }

        var content = templateElement.Elements().FirstOrDefault(child => !IsPropertyElement(child));
        if (content is null)
        {
            Report(Diagnostics.UnsupportedConstruct, templateElement, "A visual ControlTemplate needs one root element.");
            return null;
        }

        var type = ResolveElementType(content);
        if (type is null
            || (IsNativeControl(type) ? !CanEmitNativeControl(content, type) : !IsVisualElement(type)))
        {
            if (type is null || !IsNativeControl(type))
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    content,
                    "A visual ControlTemplate root must be a visual element or a native control.");
            }

            return null;
        }

        ITypeSymbol? targetType = null;
        var targetTypeAttribute = templateElement.Attribute("TargetType");
        if (targetTypeAttribute is not null)
        {
            targetType = ResolveVisualTypeReference(targetTypeAttribute.Value, templateElement);
            if (targetType is null)
            {
                return null;
            }
        }
        else
        {
            targetType = inheritedTargetType;
        }

        var methodName = "CreateVisualControlTemplate_"
            + SyntaxHelpers.SanitizeIdentifier(string.IsNullOrWhiteSpace(key) ? "Inline" + _templateNames.Count : key!);
        if (!_templateNames.Add(methodName))
        {
            Report(Diagnostics.DuplicateName, templateElement, key ?? methodName, _owner.Name);
            return null;
        }

        _helpers.Open(
            $"private {VisualFqn("VisualElement")} {methodName}({VisualFqn("VisualNameScope")} __xamlScope)");
        var previous = _current;
        var previousScope = _scopeExpression;
        _current = _helpers;
        _templateDepth++;
        _scopeExpression = "__xamlScope";
        string expression;
        try
        {
            expression = IsNativeControl(type) ? EmitNativeControl(content, type)! : EmitControl(content, type);
        }
        finally
        {
            _templateDepth--;
            _scopeExpression = previousScope;
            _current = previous;
        }

        _helpers.Line($"return {expression};");
        _helpers.Close();

        var templateVariable = NextVariable();
        _current.Line(
            $"var {templateVariable} = new {VisualFqn("VisualControlTemplate")}(__scope => this.{methodName}(__scope));");
        if (targetType is not null)
        {
            _current.Line($"{templateVariable}.TargetType = typeof({TypeName(targetType)});");
        }

        foreach (var child in templateElement.Elements().Where(IsPropertyElement))
        {
            if (ChildMemberName(child) == "Triggers")
            {
                EmitVisualTriggers(child, targetType, templateVariable);
            }
        }

        return templateVariable;
    }

    // 视觉 DataTemplate 资源：与 item 模板同形，但作为命名资源存进 Resources，可被
    // {StaticResource} 或模板选择器引用。
    private string? EmitVisualDataTemplateResource(XElement templateElement, string key)
    {
        if (_templateDepth > 0)
        {
            Report(Diagnostics.UnsupportedResource, templateElement, "Nested visual DataTemplates are not supported.");
            return null;
        }

        var content = templateElement.Elements().FirstOrDefault(child => !IsPropertyElement(child));
        if (content is null)
        {
            Report(Diagnostics.UnsupportedResource, templateElement, "A visual DataTemplate needs one root element.");
            return null;
        }

        var type = ResolveElementType(content);
        if (type is null
            || (IsNativeControl(type) ? !CanEmitNativeControl(content, type) : !IsVisualElement(type)))
        {
            if (type is null || !IsNativeControl(type))
            {
                Report(
                    Diagnostics.UnsupportedResource,
                    content,
                    "A visual DataTemplate root must be a visual element or a native control.");
            }

            return null;
        }

        var methodName = "CreateVisualDataTemplate_" + SyntaxHelpers.SanitizeIdentifier(key);
        if (!_templateNames.Add(methodName))
        {
            Report(Diagnostics.DuplicateName, templateElement, key, _owner.Name);
            return null;
        }

        _helpers.Open($"private {VisualFqn("VisualElement")} {methodName}({VisualFqn("VisualNameScope")} __xamlScope)");
        var previous = _current;
        var previousScope = _scopeExpression;
        _current = _helpers;
        _templateDepth++;
        _scopeExpression = "__xamlScope";
        string expression;
        try
        {
            expression = IsNativeControl(type) ? EmitNativeControl(content, type)! : EmitControl(content, type);
        }
        finally
        {
            _templateDepth--;
            _scopeExpression = previousScope;
            _current = previous;
        }

        _helpers.Line($"return {expression};");
        _helpers.Close();

        return $"new {VisualFqn("DataTemplate")}(this.{methodName})";
    }

    // 视觉模板属性（ItemTemplate / ContentTemplate）：模板体编成一个返回 VisualElement 的私有工厂，交给
    // 视觉 DataTemplate。模板内的 x:Name 是每实例部件、不生成宿主字段。
    private void EmitVisualTemplateProperty(XElement templateElement, string ownerExpression, string propertyName)
    {
        if (_templateDepth > 0)
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                templateElement,
                $"A nested visual {propertyName} is not supported.");
            return;
        }

        var content = templateElement.Elements().FirstOrDefault(child => !IsPropertyElement(child));
        if (content is null)
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                templateElement,
                $"A visual {propertyName} needs one root element.");
            return;
        }

        var type = ResolveElementType(content);
        if (type is null
            || (IsNativeControl(type) ? !CanEmitNativeControl(content, type) : !IsVisualElement(type)))
        {
            if (type is null || !IsNativeControl(type))
            {
                Report(
                    Diagnostics.UnsupportedConstruct,
                    content,
                    $"A visual {propertyName} root must be a visual element or a native control.");
            }

            return;
        }

        var methodName = "CreateVisualItemTemplate_" + _templateNames.Count;
        if (!_templateNames.Add(methodName))
        {
            Report(Diagnostics.DuplicateName, templateElement, methodName, _owner.Name);
            return;
        }

        _helpers.Open($"private {VisualFqn("VisualElement")} {methodName}({VisualFqn("VisualNameScope")} __xamlScope)");
        var previous = _current;
        var previousScope = _scopeExpression;
        _current = _helpers;
        _templateDepth++;
        _scopeExpression = "__xamlScope";
        string expression;
        try
        {
            expression = IsNativeControl(type) ? EmitNativeControl(content, type)! : EmitControl(content, type);
        }
        finally
        {
            _templateDepth--;
            _scopeExpression = previousScope;
            _current = previous;
        }

        _helpers.Line($"return {expression};");
        _helpers.Close();

        _current.Line(
            $"{ownerExpression}.{propertyName} = new "
            + $"{VisualFqn("DataTemplate")}(this.{methodName});");
    }

    // ItemsPanelTemplate 的模板体必须是一个 Panel；与 DataTemplate 一样编成私有工厂。
    private void EmitVisualItemsPanelTemplate(XElement propertyElement, string ownerExpression, string propertyName)
    {
        var wrapper = propertyElement.Elements().FirstOrDefault(child => ChildMemberName(child) == "ItemsPanelTemplate");
        var templateRoot = wrapper ?? propertyElement;
        var expression = EmitVisualItemsPanelTemplateCore(templateRoot, propertyName);
        if (expression is not null)
        {
            _current.Line($"{ownerExpression}.{propertyName} = {expression};");
        }
    }

    private string? EmitVisualItemsPanelTemplateResource(XElement templateElement, string key)
        => EmitVisualItemsPanelTemplateCore(templateElement, key);

    private string? EmitVisualItemsPanelTemplateCore(XElement templateElement, string nameHint)
    {
        if (_templateDepth > 0)
        {
            Report(Diagnostics.UnsupportedConstruct, templateElement, "Nested visual ItemsPanelTemplates are not supported.");
            return null;
        }

        var content = templateElement.Elements().FirstOrDefault(child => !IsPropertyElement(child));
        if (content is null)
        {
            Report(Diagnostics.UnsupportedConstruct, templateElement, "An ItemsPanelTemplate needs one root Panel.");
            return null;
        }

        var type = ResolveElementType(content);
        if (type is null || !SyntaxHelpers.DerivesFrom(type, "Easel.Visuals.Controls.Panel"))
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                content,
                "An ItemsPanelTemplate root must be an Easel.Visuals.Controls.Panel.");
            return null;
        }

        var methodName = "CreateVisualItemsPanel_"
            + SyntaxHelpers.SanitizeIdentifier(nameHint) + "_" + _templateNames.Count.ToString(CultureInfo.InvariantCulture);
        if (!_templateNames.Add(methodName))
        {
            Report(Diagnostics.DuplicateName, templateElement, nameHint, _owner.Name);
            return null;
        }

        _helpers.Open(
            $"private global::Easel.Visuals.Controls.Panel {methodName}({VisualFqn("VisualNameScope")} __xamlScope)");
        var previous = _current;
        var previousScope = _scopeExpression;
        _current = _helpers;
        _templateDepth++;
        _scopeExpression = "__xamlScope";
        string expression;
        try
        {
            expression = IsNativeControl(type) ? EmitNativeControl(content, type)! : EmitControl(content, type);
        }
        finally
        {
            _templateDepth--;
            _scopeExpression = previousScope;
            _current = previous;
        }

        _helpers.Line($"return {expression};");
        _helpers.Close();

        return $"new global::Easel.Visuals.Controls.ItemsPanelTemplate(__scope => this.{methodName}(__scope))";
    }

    private void EmitVisualStyleAttribute(XAttribute attribute, string targetExpression)
    {
        if (!TryReadStaticResourceKey(attribute.Value, out var key))
        {
            Report(
                Diagnostics.UnsupportedConstruct,
                attribute,
                "A visual Style supports only {StaticResource Key}.");
            return;
        }

        // Generated initializers assign attributes before the element is parented; ApplyStatic retries once the chain
        // is complete, so a style declared on this element or any ancestor resolves, not only one on the view root.
        _current.Line(
            $"{VisualFqn("VisualResourceLookup")}.ApplyStatic<{VisualFqn("VisualStyle")}>({targetExpression}, "
            + $"{SyntaxHelpers.Quote(key)}, __v => {targetExpression}.Style = __v);");
    }

    private void EmitVisualPropertyValue(XAttribute attribute, string targetExpression, IPropertySymbol property)
    {
        if (property.SetMethod is null)
        {
            Report(Diagnostics.UnsupportedConstruct, attribute, $"'{property.Name}' is read-only in XAML.");
            return;
        }

        if (!TryParseMarkup(attribute.Value, out var extension, out var arguments, out var positional))
        {
            var literal = CreateLiteralExpression(property.Type, attribute.Value, attribute);
            if (literal is not null)
            {
                _current.Line($"{targetExpression}.{property.Name} = {literal};");
            }

            return;
        }

        switch (extension)
        {
            case "x:Null":
            case "Null":
                _current.Line($"{targetExpression}.{property.Name} = null;");
                return;

            case "Binding":
            case "TemplateBinding":
                if (!TryGetDependencyPropertyReference(property, out var dependencyProperty))
                {
                    Report(
                        Diagnostics.UnsupportedConstruct,
                        attribute,
                        $"A binding needs a dependency property; '{property.ContainingType.Name}.{property.Name}' is a CLR property.");
                    return;
                }

                var bindingExpression = BuildBindingExpression(
                    attribute,
                    property.Type,
                    arguments,
                    positional,
                    templateBinding: extension == "TemplateBinding",
                    allowTwoWay: true,
                    isDataContextTarget: IsDataContextProperty(property));
                if (bindingExpression is not null)
                {
                    _current.Line(
                        $"{SyntaxHelpers.Fqn("VisualBindingOperations")}.Bind({targetExpression}, {dependencyProperty}, {bindingExpression});");
                }

                return;

            case "StaticResource":
                var key = arguments.TryGetValue("Key", out var explicitKey) ? explicitKey : positional;
                if (string.IsNullOrEmpty(key))
                {
                    Report(Diagnostics.UnsupportedResource, attribute, "A StaticResource reference needs a key.");
                    return;
                }

                // Foreground 的 CLR 类型是 Color，但它背后是 Brush 依赖属性；只有这一类访问器与 DP 类型
                // 不一致的属性需要走 SetValue，渐变笔刷才会落到 Foreground 上，其它资源仍走 CLR 赋值。
                if (property.Type.ToDisplayString() == "System.Drawing.Color"
                    && TryGetDependencyPropertyReference(property, out var resourceProperty))
                {
                    _current.Line(
                        $"{VisualFqn("VisualResourceLookup")}.ApplyStatic<object>({targetExpression}, "
                        + $"{SyntaxHelpers.Quote(key!)}, __v => {targetExpression}.SetValue({resourceProperty}, __v), "
                        + $"{resourceProperty});");
                    return;
                }

                _current.Line(
                    $"{VisualFqn("VisualResourceLookup")}.ApplyStatic<{TypeName(property.Type)}>({targetExpression}, "
                    + $"{SyntaxHelpers.Quote(key!)}, __v => {targetExpression}.{property.Name} = __v, "
                    + $"{ResourceTargetToken(property)});");
                return;

            case "DynamicResource":
            case "x:DynamicResource":
                var dynamicKey = arguments.TryGetValue("Key", out var explicitDynamicKey) ? explicitDynamicKey : positional;
                if (string.IsNullOrEmpty(dynamicKey))
                {
                    Report(Diagnostics.UnsupportedResource, attribute, "A DynamicResource reference needs a key.");
                    return;
                }

                // DP 目标在资源被移除时清回默认值；CLR 属性没有可清除的层，只停止更新。
                var missing = TryGetDependencyPropertyReference(property, out var dynamicProperty)
                    ? $"() => {targetExpression}.ClearValue({dynamicProperty})"
                    : "null";
                _current.Line(
                    $"{VisualFqn("VisualResourceLookup")}.BindDynamic<{TypeName(property.Type)}>({targetExpression}, "
                    + $"{SyntaxHelpers.Quote(dynamicKey!)}, __v => {targetExpression}.{property.Name} = __v, "
                    + $"{missing}, {ResourceTargetToken(property)});");
                return;

            case "x:Static":
                var staticExpression = CreateStaticExpression(
                    attribute,
                    positional ?? (arguments.TryGetValue("Member", out var member) ? member : null));
                if (staticExpression is not null)
                {
                    _current.Line($"{targetExpression}.{property.Name} = {staticExpression};");
                }

                return;

            default:
                Report(
                    Diagnostics.UnsupportedConstruct,
                    attribute,
                    $"Markup extension '{extension}' is not supported on the visual backend.");
                return;
        }
    }

    private static bool TryReadStaticResourceKey(string text, out string key)
    {
        key = string.Empty;
        if (!TryParseMarkup(text, out var extension, out var arguments, out var positional)
            || extension != "StaticResource")
        {
            return false;
        }

        key = arguments.TryGetValue("Key", out var explicitKey) ? explicitKey : positional ?? string.Empty;
        return !string.IsNullOrWhiteSpace(key);
    }

    private ITypeSymbol? ResolveTypeReference(string typeName, XElement contextElement)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return null;
        }

        var colon = typeName.IndexOf(':');
        if (colon >= 0)
        {
            var prefix = typeName.Substring(0, colon);
            var localName = typeName.Substring(colon + 1);

            var uri = GetNamespaceUriForPrefix(contextElement, prefix);
            var clrNamespace = uri is null ? null : GetClrNamespace(uri);
            if (clrNamespace is not null)
            {
                if (string.Equals(clrNamespace, SyntaxHelpers.RuntimeNamespace, StringComparison.Ordinal))
                {
                    return ResolveVisualAdapterType(localName, contextElement);
                }

                return _compilation.GetTypeByMetadataName(clrNamespace + "." + localName);
            }

            if (prefix == "v")
            {
                return ResolveVisualAdapterType(localName, contextElement);
            }

            return null;
        }

        // A fully qualified name needs no prefix resolution.
        var qualified = _compilation.GetTypeByMetadataName(typeName);
        if (qualified is not null)
        {
            return qualified;
        }

        // No prefix in a type reference means Easel too. Unknown names stay null here so the caller can report
        // its own diagnostic (InvalidStyleTargetType / UnknownType) instead of a duplicate EASEL_XAML019.
        return ResolveDefaultType(typeName, contextElement);
    }

    private static string? GetNamespaceUriForPrefix(XElement element, string prefix)
    {
        for (var current = element; current is not null; current = current.Parent)
        {
            var declaration = current.Attributes().FirstOrDefault(attribute =>
                attribute.IsNamespaceDeclaration
                && attribute.Name.LocalName == (prefix.Length == 0 ? "xmlns" : prefix));

            if (declaration is not null)
            {
                return declaration.Value;
            }
        }

        return null;
    }

    private static IEnumerable<XElement> FlattenResources(XElement propertyElement)
    {
        foreach (var child in propertyElement.Elements())
        {
            foreach (var resource in FlattenResourceEntry(child))
            {
                yield return resource;
            }
        }
    }

    private static IEnumerable<XElement> FlattenResourceEntry(XElement element)
    {
        if (element.Name.LocalName == "ResourceDictionary")
        {
            foreach (var child in element.Elements())
            {
                foreach (var inner in FlattenResourceEntry(child))
                {
                    yield return inner;
                }
            }

            yield break;
        }

        yield return element;
    }

    private bool TryCreateResourceExpression(XElement resource, out string expression)
    {
        expression = "null";

        if (resource.Name.NamespaceName == SyntaxHelpers.XamlNamespace)
        {
            ITypeSymbol? type = resource.Name.LocalName switch
            {
                "String" => _compilation.GetSpecialType(SpecialType.System_String),
                "Int32" => _compilation.GetSpecialType(SpecialType.System_Int32),
                "Int64" => _compilation.GetSpecialType(SpecialType.System_Int64),
                "Double" => _compilation.GetSpecialType(SpecialType.System_Double),
                "Single" => _compilation.GetSpecialType(SpecialType.System_Single),
                "Decimal" => _compilation.GetSpecialType(SpecialType.System_Decimal),
                "Boolean" => _compilation.GetSpecialType(SpecialType.System_Boolean),
                "Color" => _compilation.GetTypeByMetadataName("System.Drawing.Color"),
                "FontWeight" => _compilation.GetTypeByMetadataName("Easel.Visuals.FontWeight"),
                "Thickness" => _compilation.GetTypeByMetadataName("Easel.Controls.Thickness"),
                "PointF" => _compilation.GetTypeByMetadataName("System.Drawing.PointF"),
                _ => null,
            };

            if (type is null)
            {
                Report(Diagnostics.UnsupportedResource, resource, $"x:{resource.Name.LocalName} is not a supported resource type.");
                return false;
            }

            if (!LiteralFactory.TryCreate(type, resource.Value, _nullableAware, out expression, out _))
            {
                Report(Diagnostics.UnsupportedValue, resource, resource.Value, type.ToDisplayString());
                return false;
            }

            return true;
        }

        var resourceType = ResolveElementType(resource);
        if (resourceType is null)
        {
            if (!IsReported(resource))
            {
                Report(Diagnostics.UnknownType, resource, resource.Name.LocalName);
            }

            return false;
        }

        if (resource.HasElements)
        {
            if (SyntaxHelpers.DerivesFrom(resourceType, SyntaxHelpers.ControlMetadataName))
            {
                Report(
                    Diagnostics.UnsupportedResource,
                    resource,
                    "A Control resource must be empty; declare its content where the resource is used.");
                return false;
            }

            var objectExpression = EmitXamlObject(resource, resourceType);
            if (objectExpression is null)
            {
                return false;
            }

            expression = objectExpression;
            return true;
        }

        if (LiteralFactory.TryCreate(resourceType, resource.Value, _nullableAware, out expression, out _))
        {
            return true;
        }

        // 空元素 = 对象资源：new 一个实例并把属性写上去。选择器这类无字面量的对象因此能像样式一样声明。
        if (string.IsNullOrWhiteSpace(resource.Value))
        {
            var variable = NextVariable();
            _current.Line($"var {variable} = new {TypeName(resourceType)}();");
            ApplyAttributes(resource, resourceType, variable);
            expression = variable;
            return true;
        }

        Report(Diagnostics.UnsupportedValue, resource, resource.Value, resourceType.ToDisplayString());
        return false;
    }

    private ITypeSymbol? ResolveElementType(XElement element)
    {
        var uri = element.Name.NamespaceName;
        var localName = element.Name.LocalName;

        if (uri == SyntaxHelpers.XamlNamespace)
        {
            return null;
        }

        // Unprefixed elements (and the empty namespace) mean Easel types.
        if (uri.Length == 0 || uri == SyntaxHelpers.PresentationNamespace)
        {
            return ResolveUnprefixedType(localName, element);
        }

        // 显式 clr-namespace 优先于历史 `v:` 约定：视觉后端的 .Visuals / .Visuals.Controls 才能按原 URI 解析，
        // 而 .Xaml 仍回退到适配器命名空间（Controls / Shapes / Runtime）。
        var clrNamespace = GetClrNamespace(uri);
        if (clrNamespace is not null)
        {
            if (string.Equals(clrNamespace, SyntaxHelpers.RuntimeNamespace, StringComparison.Ordinal))
            {
                return ResolveVisualAdapterType(localName, element);
            }

            // System.Windows.Forms resolves like any other clr-namespace: the element pass decides whether the
            // type is a native control (wrapped in NativeElement) or something that cannot be declared.
            return _compilation.GetTypeByMetadataName(clrNamespace + "." + localName);
        }

        // A legacy `v:` prefix still means the adapter namespaces: controls live in `.Xaml.Controls`, every other
        // runtime type lives in `.Xaml`. This holds when the prefix maps to a non-clr URI.
        if (GetPrefixForNamespace(element, uri) == "v")
        {
            return ResolveVisualAdapterType(localName, element);
        }

        return null;
    }

    // 视觉运行时是唯一的 XAML 后端：控件在 .Visuals.Controls，形状在 .Visuals.Controls.Shapes，
    // 其余辅助类型（如 DataTemplate）在 .Visuals。Thickness / GridLength / RowDefinition 这类共享原语
    // 仍在 .Xaml.Controls（现只保留原语），作为最后回落。
    private ITypeSymbol? ResolveVisualAdapterType(string localName, XObject? source)
    {
        var controlType = _compilation.GetTypeByMetadataName(SyntaxHelpers.VisualControlsNamespace + "." + localName);
        if (controlType is not null)
        {
            return controlType;
        }

        var shapeType = _compilation.GetTypeByMetadataName(SyntaxHelpers.VisualShapesNamespace + "." + localName);
        if (shapeType is not null)
        {
            return shapeType;
        }

        return _compilation.GetTypeByMetadataName(SyntaxHelpers.VisualsNamespace + "." + localName)
            ?? _compilation.GetTypeByMetadataName(SyntaxHelpers.ControlsNamespace + "." + localName)
            ?? _compilation.GetTypeByMetadataName(SyntaxHelpers.ShapesNamespace + "." + localName)
            ?? _compilation.GetTypeByMetadataName(SyntaxHelpers.RuntimeNamespace + "." + localName);
    }

    private ITypeSymbol? ResolveDefaultType(string localName, XObject? source)
        => ResolveVisualAdapterType(localName, source);

    /// <summary>
    /// Resolves an unprefixed type name against the Easel namespaces selected by the root type.
    /// </summary>
    /// <remarks>
    /// No prefix means the Easel visual backend. A template/Demo type needs
    /// <c>local:</c>; an unprefixed name that resolves to no Easel namespace is reported instead of
    /// silently falling back, so the same markup cannot mean different things in different assemblies.
    /// </remarks>
    private ITypeSymbol? ResolveUnprefixedType(string localName, XObject? source)
    {
        var type = ResolveDefaultType(localName, source);
        if (type is not null)
        {
            return type;
        }

        if (source is not null)
        {
            // 同一处不再补一条泛化的 UnknownType：两条诊断说的是同一件事。
            _reportedSources.Add(source);
        }

        Report(Diagnostics.UnprefixedTypeNotEasel, source, localName);
        return null;
    }

    private bool IsReported(XObject? source) => source is not null && _reportedSources.Contains(source);

    private static string? GetPrefixForNamespace(XElement element, string uri)
    {
        try
        {
            return element.GetPrefixOfNamespace(XNamespace.Get(uri));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool IsVNamespace(XObject source, string uri)
    {
        var element = source switch
        {
            XAttribute attribute => attribute.Parent,
            XElement node => node,
            _ => null,
        };

        return element is not null && GetPrefixForNamespace(element, uri) == "v";
    }

    private static string? GetClrNamespace(string uri)
    {
        const string prefix = "clr-namespace:";
        if (!uri.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var body = uri.Substring(prefix.Length);
        var semicolon = body.IndexOf(';');
        return semicolon >= 0 ? body.Substring(0, semicolon) : body;
    }

    private static IPropertySymbol? FindProperty(ITypeSymbol type, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers(name))
            {
                if (member is IPropertySymbol property)
                {
                    return property;
                }
            }
        }

        return null;
    }

    private static IEventSymbol? FindEvent(ITypeSymbol type, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers(name))
            {
                if (member is IEventSymbol eventSymbol)
                {
                    return eventSymbol;
                }
            }
        }

        return null;
    }

    private static bool HasMember(ITypeSymbol type, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetMembers(name).Length > 0)
            {
                return true;
            }
        }

        return false;
    }

    private string ResourceTargetToken(IPropertySymbol property)
        => TryGetDependencyPropertyReference(property, out var reference)
            ? reference
            : SyntaxHelpers.Quote($"{property.ContainingType.ToDisplayString()}.{property.Name}");

    private bool TryGetDependencyPropertyReference(IPropertySymbol property, out string reference)
    {
        foreach (var attribute in property.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() != "Easel.XamlPropertyAttribute")
            {
                continue;
            }

            SyntaxHelpers.TryGetAttributeName(attribute, property.Name, out var name);
            reference = $"{TypeName(property.ContainingType)}.{name}Property";
            return true;
        }

        for (var type = property.ContainingType; type is not null; type = type.BaseType)
        {
            var field = type.GetMembers(property.Name + "Property")
                .OfType<IFieldSymbol>()
                .FirstOrDefault(candidate => candidate.Type.ToDisplayString() == SyntaxHelpers.DependencyPropertyMetadataName);

            if (field is not null)
            {
                reference = $"{TypeName(type)}.{field.Name}";
                return true;
            }
        }

        reference = string.Empty;
        return false;
    }

    private static bool IsCollection(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol named && (named.Name == "IList" || named.Name == "ICollection"))
        {
            return true;
        }

        return type.AllInterfaces.Any(candidate => candidate.ToDisplayString() == "System.Collections.IList");
    }


    private static bool IsVisualElement(ITypeSymbol type)
        => SyntaxHelpers.DerivesFrom(type, SyntaxHelpers.VisualElementMetadataName);

    private static bool IsResourceDictionary(ITypeSymbol type)
        => SyntaxHelpers.DerivesFrom(type, "Easel.ResourceDictionary");

    private static bool IsWindow(ITypeSymbol type)
        => SyntaxHelpers.DerivesFrom(type, SyntaxHelpers.WindowMetadataName);

    private static string VisualFqn(string simpleName) => $"global::Easel.Visuals.{simpleName}";

    private static bool CanAssign(ITypeSymbol from, ITypeSymbol to)
    {
        for (var current = from; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, to))
            {
                return true;
            }
        }

        return to.SpecialType == SpecialType.System_Object;
    }

    private static bool IsPropertyElement(XElement element) => element.Name.LocalName.IndexOf('.') >= 0;

    private static bool IsResourcesProperty(XElement element) => IsPropertyElement(element)
        && element.Name.LocalName.EndsWith(".Resources", StringComparison.Ordinal);

    private static string? GetXName(XElement element)
        => element.Attribute(XName.Get("Name", SyntaxHelpers.XamlNamespace))?.Value;

    private string NextVariable() => "__xaml" + (++_variableCounter).ToString(CultureInfo.InvariantCulture);

    private static bool TryParseMarkup(
        string text,
        out string extension,
        out Dictionary<string, string> arguments,
        out string? positional)
    {
        extension = string.Empty;
        arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        positional = null;

        text = text.Trim();
        if (text.Length < 3 || text[0] != '{' || text[text.Length - 1] != '}')
        {
            return false;
        }

        var body = text.Substring(1, text.Length - 2).Trim();
        if (body.Length == 0)
        {
            return false;
        }

        var split = IndexOfTopLevel(body, static character => character is ' ' or ',' or '\t');
        if (split < 0)
        {
            extension = body;
            return true;
        }

        extension = body.Substring(0, split).Trim();
        var rest = body.Substring(split + 1);

        foreach (var part in SplitTopLevel(rest, ','))
        {
            var piece = part.Trim();
            if (piece.Length == 0)
            {
                continue;
            }

            var equals = IndexOfTopLevel(piece, static character => character == '=');
            if (equals < 0)
            {
                positional = TrimQuotes(piece);
                continue;
            }

            var key = piece.Substring(0, equals).Trim();
            var value = TrimQuotes(piece.Substring(equals + 1).Trim());
            arguments[key] = value;
        }

        return true;
    }

    // 标记扩展可以嵌套（Converter={StaticResource X}、AncestorType={x:Type local:Foo}），
    // 所以分隔只认顶层；引号与方括号里的逗号和等号属于值本身。
    private static int IndexOfTopLevel(string text, Func<char, bool> predicate)
    {
        var depth = 0;
        var quote = '\0';
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (quote != '\0')
            {
                if (character == quote && (index == 0 || text[index - 1] != '\\'))
                {
                    quote = '\0';
                }

                continue;
            }

            switch (character)
            {
                case '\'':
                case '"':
                    quote = character;
                    continue;

                case '{':
                case '[':
                case '(':
                    depth++;
                    continue;

                case '}':
                case ']':
                case ')':
                    depth = Math.Max(0, depth - 1);
                    continue;
            }

            if (depth == 0 && predicate(character))
            {
                return index;
            }
        }

        return -1;
    }

    private static IEnumerable<string> SplitTopLevel(string text, char separator)
    {
        var start = 0;
        var depth = 0;
        var quote = '\0';
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (quote != '\0')
            {
                if (character == quote && (index == 0 || text[index - 1] != '\\'))
                {
                    quote = '\0';
                }

                continue;
            }

            switch (character)
            {
                case '\'':
                case '"':
                    quote = character;
                    continue;

                case '{':
                case '[':
                case '(':
                    depth++;
                    continue;

                case '}':
                case ']':
                case ')':
                    depth = Math.Max(0, depth - 1);
                    continue;
            }

            if (depth == 0 && character == separator)
            {
                yield return text.Substring(start, index - start);
                start = index + 1;
            }
        }

        yield return text.Substring(start);
    }

    private static string TrimQuotes(string value)
    {
        if (value.Length >= 2
            && ((value[0] == '\'' && value[value.Length - 1] == '\'')
                || (value[0] == '"' && value[value.Length - 1] == '"')))
        {
            return value.Substring(1, value.Length - 2);
        }

        return value;
    }

    private Location GetLocation(XObject node)
    {
        if (node is IXmlLineInfo info && info.HasLineInfo())
        {
            var line = Math.Max(0, info.LineNumber - 1);
            var column = Math.Max(0, info.LinePosition - 1);
            return Location.Create(
                _filePath,
                default(TextSpan),
                new LinePositionSpan(
                    new LinePosition(line, column),
                    new LinePosition(line, column + 1)));
        }

        return Location.None;
    }

    private void Report(DiagnosticDescriptor descriptor, XObject? node, params object?[] arguments)
    {
        _production.ReportDiagnostic(Diagnostic.Create(
            descriptor,
            node is null ? Location.None : GetLocation(node),
            arguments));
    }

    private void ReportAt(DiagnosticDescriptor descriptor, Location location, params object?[] arguments)
    {
        _production.ReportDiagnostic(Diagnostic.Create(descriptor, location, arguments));
    }
}
