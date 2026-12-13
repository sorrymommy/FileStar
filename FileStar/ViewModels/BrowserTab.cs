using System.Windows.Media;

namespace FileStar.ViewModels;

/// <summary>A tab: the location it shows and its own back/forward history.</summary>
public sealed class BrowserTab(string path) : ObservableObject
{
    /// <summary>Long enough for a project name, short enough that a tab stays a tab.</summary>
    public const int MaxAliasLength = 40;

    string _path = path;
    string? _alias;
    bool _isActive, _isPinned;

    public string FullPath
    {
        get => _path;
        set
        {
            if (Set(ref _path, value))
            {
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(ToolTip));
                OnPropertyChanged(nameof(Icon));
            }
        }
    }

    /// <summary>What the tab strip shows: the alias if the tab has one, else the folder's name.</summary>
    public string Title => _alias ?? LocationName;

    /// <summary>The name of where the tab is, whatever it is called.</summary>
    public string LocationName => Locations.DisplayName(_path);

    /// <summary>The name the user gave the tab (별칭); it stays while the tab goes from folder to folder. Null for none.</summary>
    public string? Alias
    {
        get => _alias;
        set
        {
            if (!Set(ref _alias, NormalizeAlias(value)))
                return;
            OnPropertyChanged(nameof(HasAlias));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(ToolTip));
        }
    }

    public bool HasAlias => _alias != null;

    /// <summary>An aliased tab no longer says where it is, so its tooltip does.</summary>
    public string ToolTip => _alias == null ? _path : $"{_alias}\n{_path}";

    /// <summary>
    /// One line of at most <see cref="MaxAliasLength"/> characters, or null for none. Also applied to aliases read
    /// from the settings file, which can be edited by hand.
    /// </summary>
    public static string? NormalizeAlias(string? text)
    {
        if (text == null)
            return null;
        string line = string.Concat(text.Select(c => IsInvisible(c) ? ' ' : c)).Trim();
        if (line.Length > MaxAliasLength)
        {
            // Not through the middle of a surrogate pair (an emoji).
            int length = char.IsHighSurrogate(line[MaxAliasLength - 1]) ? MaxAliasLength - 1 : MaxAliasLength;
            line = line[..length].TrimEnd();
        }
        return line.Length == 0 ? null : line;
    }

    /// <summary>Line breaks, and the zero-width and text-direction marks that could make a tab blank or read backwards.</summary>
    static bool IsInvisible(char c) => char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Control
        or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
        or System.Globalization.UnicodeCategory.ParagraphSeparator;
    public bool IsThisPc => Locations.IsThisPc(_path);

    /// <summary>The tab shows a list rather than a real folder (내 PC, search or tag results).</summary>
    public bool IsVirtual => Locations.IsVirtual(_path);

    /// <summary>The search or tag list the tab shows, if any.</summary>
    public SearchLocation? Search => SearchLocation.TryParse(_path);

    public override string ToString() => Title;   // what screen readers and UI Automation read for the tab

    public ImageSource? Icon => IsThisPc ? ShellInfo.ThisPcIcon
        : Search is { } search ? (search.Kind == SearchKind.Tag ? ShellInfo.TagIcon : ShellInfo.SearchIcon)
        : Locations.IsServer(_path) ? ShellInfo.ComputerIcon
        // A drive's own icon; a shared folder's would be asked of the network, on the UI thread.
        : ShellInfo.GetIcon(_path, true, Locations.IsRoot(_path) && !Locations.IsUnc(_path));

    public bool IsActive
    {
        get => _isActive;
        set => Set(ref _isActive, value);
    }

    /// <summary>Pinned (고정) tabs can't be closed until they are unpinned.</summary>
    public bool IsPinned
    {
        get => _isPinned;
        set => Set(ref _isPinned, value);
    }

    public Stack<string> Back { get; } = new();
    public Stack<string> Forward { get; } = new();

    /// <summary>Goes to <paramref name="path"/>, remembering where the tab was.</summary>
    public void Visit(string path)
    {
        Back.Push(FullPath);
        Forward.Clear();
        FullPath = path;
    }

    /// <summary>One step back; returns the location left, or null if there is no history.</summary>
    public string? StepBack()
    {
        if (Back.Count == 0)
            return null;
        string previous = FullPath;
        Forward.Push(previous);
        FullPath = Back.Pop();
        return previous;
    }

    public string? StepForward()
    {
        if (Forward.Count == 0)
            return null;
        string previous = FullPath;
        Back.Push(previous);
        FullPath = Forward.Pop();
        return previous;
    }
}
