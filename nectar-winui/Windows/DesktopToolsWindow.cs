using FileAttributes = System.IO.FileAttributes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Services;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

internal sealed class DesktopToolsWindow : Window
{
    private readonly Dictionary<string,Button> sections = [];
    private readonly ScrollViewer scrollView;
    private readonly StackPanel body = new() { Spacing = 12 };
    private readonly TextBlock status = Note("");
    private readonly StackPanel tourFooter = Row();
    private readonly TextBlock heading = new() { FontSize = 24, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private readonly DispatcherTimer dwell = new() { Interval = TimeSpan.FromMilliseconds(620) };
    private static readonly List<string> basket = [];
    private readonly Dictionary<int,CheckBox> choices=[];
    internal void FocusGesture(string key)
    {
        int id=EverydayRules.GestureId(key);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,()=>{
            if(closed||page!="Keys"||!choices.TryGetValue(id,out var control))return;
            control.Focus(FocusState.Keyboard);
            control.StartBringIntoView(new BringIntoViewOptions{VerticalAlignmentRatio=.4,AnimationDesired=false});
            status.Text=(control.IsChecked==true?"On · ":"Off · ")+EverydayRules.GestureTitle(id);
        });
    }
    private readonly TextBox bindings = new() { AcceptsReturn = true, Height = 150, TextWrapping = TextWrapping.Wrap,
        PlaceholderText = "code.exe,Ctrl+Alt+C,Copy reference\n*,Alt+Shift+N,New item" };
    private readonly TextBlock conflicts = Note("");
    private readonly TextBlock addCount = Note("");
    private string page = "", folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private string? pending;
    private nint target;
    private int generation;
    private bool closed;
    private static readonly string Storage = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Nectar","shortcuts.csv");

    private static TextBlock Note(string value) => new() { Text = value, TextWrapping = TextWrapping.Wrap, Opacity = .82 };
    private static StackPanel Row(params UIElement[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var item in items) row.Children.Add(item);
        return row;
    }
    private Button Btn(string label, Action action)
    {
        var button = new Button { Content = label, CornerRadius = new CornerRadius(8) };
        button.Click += (_,_) => Guard(action);
        return button;
    }
    private void Guard(Action action)
    {
        try { action(); } catch(Exception e) { status.Text = e.Message; }
    }
    private async void Run(Func<Task> action)
    {
        try { await action(); } catch(Exception e) { if (!closed) status.Text = e.Message; }
    }

    public DesktopToolsWindow()
    {
        Title = "Nectar  ·  Desktop tools";
        var root = new Grid { Padding = new Thickness(22), RowSpacing = 14, RequestedTheme = ElementTheme.Dark,
            Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255,23,23,26)) };
        foreach (var size in new[]{GridLength.Auto, GridLength.Auto, new GridLength(1,GridUnitType.Star),GridLength.Auto,GridLength.Auto})
            root.RowDefinitions.Add(new RowDefinition { Height = size });
        var tabs = Row();
        foreach (var tab in new[]{"Files","Basket","Sort","Park","Keys"})
        {
            var label = tab switch { "Sort" => "Sort downloads", "Park" => "Park window", "Keys" => "Shortcuts", _ => tab };
            var button = Btn(label,()=>ShowPage(tab));
            sections.Add(tab,button);
            tabs.Children.Add(button);
        }
        var scroll = scrollView = new ScrollViewer { Content = body, HorizontalScrollMode = ScrollMode.Disabled };
        tourFooter.Visibility = Visibility.Collapsed;
        tourFooter.Children.Add(Btn("All gestures", () => ShowPage("Keys")));
        tourFooter.Children.Add(Btn("Find actions", () => ((App)Application.Current).ShowSpotlight("? ")));
        tourFooter.Children.Add(Btn("Done", Close));
        foreach (var element in new FrameworkElement[]{tabs,heading,scroll,status,tourFooter})
        {
            Grid.SetRow(element,root.Children.Count);
            root.Children.Add(element);
        }
        tabs.Children.Add(Btn("Undo",DesktopTools.Undo));
        Content = root;
        ToolGlass.Attach(this,root);
        int dark = 1;
        Interop.Win32InteropHelper.DwmSetWindowAttribute(WindowNative.GetWindowHandle(this),20,ref dark,sizeof(int));
        var area = Interop.Win32InteropHelper.GetMonitorInfoFromCursor().rcWork;
        double dpi = Math.Max(1,Interop.Win32InteropHelper.GetDpiForWindow(WindowNative.GetWindowHandle(this))/96d);
        int width = Math.Min(area.Width,(int)(670*dpi)),height = Math.Min(area.Height,(int)(560*dpi));
        AppWindow.MoveAndResize(new global::Windows.Graphics.RectInt32(area.Left+(area.Width-width)/2,
            area.Top+(area.Height-height)/2,width,height));
        dwell.Tick += (_,_) =>
        {
            dwell.Stop();
            if (pending is string path && page == "Files") Guard(()=>Browse(path));
        };
        Closed += (_,_) => { closed = true; generation++; dwell.Stop(); };
        Guard(()=>{ if (File.Exists(Storage)) bindings.Text = File.ReadAllText(Storage); });
        bindings.TextChanged += (_,_) => CheckKeys();
    }

    private static readonly HashSet<string> shown=[];
    private void FirstHint(string key,string tip)
    {
        if(!shown.Add(key))return;
        try
        {
            using var prefs=Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Nectar\Hints");
            if(prefs.GetValue(key) is 1)return;
            status.Text=tip;
            prefs.SetValue(key,1);
        }
        catch{}
    }

    public void ShowPage(string tab, nint hwnd = 0, string? file = null)
    {
        if (hwnd!=0) target = DesktopTools.Name(hwnd).Length > 0 ? hwnd : 0;
        body.KeyboardAccelerators.Clear();
        foreach (var (key,button) in sections)
        {
            bool selected = key == (tab=="Paste" ? "Files" : tab);
            button.Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(
                (byte)(selected ? 235 : 20),250,250,250));
            button.Foreground = new SolidColorBrush(selected ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White);
        }
        if(page!=tab && body.IsLoaded && !App.GamingMode.IsActive)
        {
            var visual=Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(body);
            visual.StopAnimation("Opacity");
            visual.Opacity=.65f;
            Interop.DisplayMotionHelper.AnimateElementOpacity(body,1f,TimeSpan.FromMilliseconds(115));
        }
        page = tab;
        generation++;
        pending = null;
        dwell.Stop();
        status.Text = "";
        tourFooter.Visibility = tab == "Tour" ? Visibility.Visible : Visibility.Collapsed;
        if(tab=="Basket")FirstHint("Basket","Drag all into a chat, or use Share to choose an app.");
        if(tab=="Files")FirstHint("Files","Right-click a file for Quick Look, Share and Rename. Hold Alt for Copy Path.");
        if(tab=="Keys")FirstHint("Keys","Enable a gesture here. Search for its name in Spotlight to find it again.");
        body.Children.Clear();
        heading.Text = tab;
        if (tab=="Paste" && file!=null)
        {
            page="Files";
            Guard(()=>Browse(file));
            DispatcherQueue.TryEnqueue(()=>Guard(()=>Paste(file)));
            return;
        }
        scrollView?.ChangeView(null,0,null,true);
        Guard(() =>
        {
            switch(tab)
            {
                case "Files":
                    if (file != null && File.Exists(file))
                    {
                        folder = Path.GetDirectoryName(file)!;
                        Actions(file);
                    }
                    else Browse(file ?? folder);
                    break;
                case "Basket": Basket(); break;
                case "Sort": Run(Preview); break;
                case "Keys": Keys(); break;
                case "Tour": Tour(); break;
                case "Welcome": Welcome(); break;
                case "Park": Park(); break;
            }
        });
    }

#if CI_SMOKE || DEBUG
    internal void VerifyTourLayout()
    {
        var root = (FrameworkElement)Content;
        root.UpdateLayout();
        var origin = tourFooter.TransformToVisual(root).TransformPoint(new(0, 0));
        if (page != "Tour" || tourFooter.Visibility != Visibility.Visible ||
            tourFooter.ActualHeight < 28 || origin.Y + tourFooter.ActualHeight > root.ActualHeight + 1 ||
            tourFooter.Children.Cast<FrameworkElement>().Any(b => b.ActualWidth <= 0 ||
                b.TransformToVisual(root).TransformPoint(new(0, 0)).X + b.ActualWidth > root.ActualWidth + 1))
            throw new InvalidOperationException("Gesture practice actions are clipped.");
    }

    internal void ExerciseNavigation()
    {
        ShowPage("Tour");
        if(body.Children.OfType<CheckBox>().Count()!=3)throw new InvalidOperationException("Missing optional setup");
        ShowPage("Keys");
        if(!body.Children.Contains(bindings) || body.Children.OfType<CheckBox>().Count()<10)
            throw new InvalidOperationException("Gesture choices missing");
        ShowPage("Basket");
        if(!heading.Text.Contains("basket",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Basket did not reopen");
    }
#endif
    internal void AfterUndo(string message)
    {
        if(page is "Files" or "Sort" or "Basket" or "Keys" or "Tour")ShowPage(page);
        status.Text=message;
    }

    private static void TrackMove(string source,string dest)
    {
        var file=new FileInfo(dest);
        if(!file.Exists)return;
        long length=file.Length;
        var stamp=file.LastWriteTimeUtc;
        ChangeHistory.Session.Add("file move",()=>{
            if(!EverydayRules.CanRestore(dest,source,length,stamp))return false;
            File.Move(dest,source,false);

            UpdateCollectedPath(dest,source);
            return true;
        });
    }

    private async Task Rename(string source)
    {
        var file=new FileInfo(source);
        if(!file.Exists)return;
        var name=new TextBox{Text=file.Name,Header="File name"};
        name.Loaded+=(_,_)=>{name.Focus(FocusState.Programmatic);name.Select(0,EverydayRules.NameLength(name.Text));};
        var dialog=new ContentDialog{XamlRoot=body.XamlRoot,Title="Rename file",Content=name,PrimaryButtonText="Rename",CloseButtonText="Cancel"};
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary)return;
        var value=name.Text.Trim();
        if(value==file.Name)return;
        if(value.Length==0 || value.EndsWith('.') || value.IndexOfAny(Path.GetInvalidFileNameChars())>=0)
            throw new IOException("Choose a valid file name.");
        var dest=Path.Combine(file.DirectoryName!,value);
        File.Move(source,dest,false);
        TrackMove(source,dest);
        UpdateCollectedPath(source,dest);
        ShowPage(page);
        status.Text="Renamed to "+value+" · Undo available";
    }

    private void Actions(string path)
    {
        heading.Text = Path.GetFileName(path);
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        body.Children.Add(Note(path));
        body.Children.Add(Row(Btn("Share…",()=>((App)Application.Current).ShareFiles([path], this)), Btn("Add to basket",()=>{ Add(path); ShowPage("Basket"); }),
            Btn("Open file ring",()=>((App)Application.Current).ShowRadialRingAtCursor(path))));
        body.Children.Add(Row(Btn("Quick Look",()=>FilePeek.ShowFile(path)),Btn("Rename…",()=>Run(()=>Rename(path)))));
        body.Children.Add(Row(Btn("Copy path",()=>Copy(path)),Btn("Copy name",()=>Copy(Path.GetFileName(path))),
            Btn("Browse folder",()=>ShowPage("Files"))));
    }

    private static void Copy(string path)
    {
        var data = new DataPackage();
        data.SetText(path);
        Clipboard.SetContent(data);
    }

    private static void UpdateCollectedPath(string source, string dest)
    {
        int i = basket.FindIndex(f => f.Equals(source,StringComparison.OrdinalIgnoreCase));
        if (i >= 0) basket[i] = dest;
    }

    private void Add(string path)
    {
        if (File.Exists(path) && !basket.Contains(path,StringComparer.OrdinalIgnoreCase)) basket.Add(path);
        addCount.Text = $"Basket  ·  {basket.Count} files";
    }

    private void Accept(FrameworkElement item, string? directory = null)
    {
        item.AllowDrop = true;
        item.DragOver += (_,e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.Handled = true;
            if (directory != null && pending != directory)
            {
                dwell.Stop();
                pending = directory;
                dwell.Start();
            }
        };
        item.DragLeave += (_,_) => { if (pending == directory) { dwell.Stop(); pending = null; } };
        item.Drop += async (_,e) =>
        {
            e.Handled = true;
            pending = null;
            dwell.Stop();
            var deferral = e.GetDeferral();
            try
            {
                if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
                var files = (await e.DataView.GetStorageItemsAsync()).OfType<StorageFile>().ToList();
                if (directory == null)
                {
                    foreach (var f in files) Add(f.Path);
                    ShowPage("Basket");
                }
                else
                {
                    var dest = await StorageFolder.GetFolderFromPathAsync(directory);
                    foreach (var f in files) await f.CopyAsync(dest,f.Name,NameCollisionOption.FailIfExists);
                    if (page == "Files") Browse(folder);
                    status.Text = $"Copied {files.Count} files to {directory}";
                }
            }
            catch(Exception ex) { status.Text = ex.Message; }
            finally { deferral.Complete(); }
        };
    }

    private Button FolderButton(string dir, string title)
    {
        var button = Btn(title,()=>Browse(dir));
        Accept(button,dir);
        ToolTipService.SetToolTip(button,dir);
        return button;
    }

    private void Browse(string path)
    {
        if (!Directory.Exists(path)) throw new IOException("Folder unavailable.");
        folder = path;
        scrollView.ChangeView(null,0,null,true);
        int token = ++generation;
        dwell.Stop();
        pending = null;
        body.Children.Clear();
        heading.Text = "Files";
        var crumbs = Row();
        for (DirectoryInfo? d = new(path); d != null; d = d.Parent)
            crumbs.Children.Insert(0,FolderButton(d.FullName,d.Name));
        body.Children.Add(new ScrollViewer { Content = crumbs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled });
        body.Children.Add(Row(Btn("Choose folder",()=>Run(async()=>{
            var picker = new FolderPicker();
            InitializeWithWindow.Initialize(picker,WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add("*");
            if (await picker.PickSingleFolderAsync() is StorageFolder pick && page == "Files") Browse(pick.Path);
        })), Btn("Paste PNG…",()=>Paste(path)),Btn("Explorer",()=>{ using var process=Process.Start(new ProcessStartInfo(path){UseShellExecute=true}); })));
        body.Children.Add(Row(Btn("Paste files",()=>Run(()=>PasteFiles(path,false))),Btn("Move here…",()=>Run(()=>PasteFiles(path,true))),Btn("Smart folders",SmartFolders)));
        body.Children.Add(Note("Hover through folders while dragging. Drop on a folder to copy files. Right-click for actions or press Ctrl+V here to save a clipboard image."));
        var pasteKey = new Microsoft.UI.Xaml.Input.KeyboardAccelerator
        {
            Key=global::Windows.System.VirtualKey.V,
            Modifiers=global::Windows.System.VirtualKeyModifiers.Control
        };
        pasteKey.Invoked+=(_,e)=>{
            if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(body.XamlRoot) is TextBox) return;
            if (Clipboard.GetContent().Contains(StandardDataFormats.StorageItems))
            {
                e.Handled=true;
                Run(()=>PasteFiles(path,false));
            }
            else if (Clipboard.GetContent().Contains(StandardDataFormats.Bitmap))
            {
                e.Handled=true;
                Guard(()=>Paste(path));
            }
        };
        body.KeyboardAccelerators.Clear();
        body.KeyboardAccelerators.Add(pasteKey);
        var filter = new TextBox { PlaceholderText = "Filter this folder" };
        body.Children.Add(filter);
        var list = new StackPanel { Spacing = 4, MinHeight=80,
            Background=new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        body.Children.Add(list);
        Accept(list,path);
        Run(async()=>{
            var entries = await Task.Run(()=>Directory.EnumerateFileSystemEntries(path)
                .Select(p=>(Path:p,Dir:Directory.Exists(p))).OrderByDescending(x=>x.Dir).ThenBy(x=>x.Path).ToList());
            if (generation != token) return;
            void Render()
            {
                list.Children.Clear();
                foreach (var entry in entries.Where(x=>Path.GetFileName(x.Path).Contains(filter.Text,StringComparison.OrdinalIgnoreCase)).Take(100))
                {
                    string p = entry.Path;
                    string name = Path.GetFileName(p);
                    var btn = entry.Dir ? FolderButton(p,"›   "+name) : Btn("+   "+name,()=>{Add(p);status.Text=addCount.Text;});
                    btn.HorizontalAlignment = HorizontalAlignment.Stretch;
                    btn.HorizontalContentAlignment = HorizontalAlignment.Left;
                    if (!entry.Dir)
                    {
                        btn.ContextFlyout = FileMenu(p);
                        btn.CanDrag = true;
                        btn.DragStarting += (_,e) => Drag(e,[p]);
                    }
                    list.Children.Add(btn);
                }
                if(list.Children.Count==0)list.Children.Add(Note(filter.Text.Length>0?"No matches. Clear the filter to see all files.":"This folder is empty. Drop files here or paste a screenshot."));
            }
            filter.TextChanged += (_,_)=>Render();
            Render();
            status.Text = $"{entries.Count} items · First 100 matches shown · Click a file to collect it";
        });
    }

    private MenuFlyout FileMenu(string path)
    {
        var menu = new MenuFlyout();
        void Item(string title, Action action)
        {
            var item = new MenuFlyoutItem { Text=title };
            item.Click += (_,_)=>Guard(action);
            menu.Items.Add(item);
        }
        if (File.Exists(path)) Item("Quick Look",()=>FilePeek.ShowFile(path));
        if (File.Exists(path)) Item("Rename…",()=>Run(()=>Rename(path)));
        if (File.Exists(path)) Item("Share…",()=>((App)Application.Current).ShareFiles([path], this));
        if (page!="Basket") Item("Add to basket",()=>{Add(path);status.Text=addCount.Text;});
        Item("Show in Explorer",()=>{
            using var proc=Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""){UseShellExecute=true});
        });
        Item("Open file ring",()=>((App)Application.Current).ShowRadialRingAtCursor(path));
        menu.Items.Add(new MenuFlyoutSeparator());
        var copy=new MenuFlyoutItem();
        bool alternate=false;
        var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(60)};
        void RefreshCopy()
        {
            alternate=(Interop.Win32InteropHelper.GetAsyncKeyState(0x12)&0x8000)!=0;
            copy.Text=alternate?"Copy path":"Copy name";
        }
        ToolTipService.SetToolTip(copy,"Hold Alt to copy the full path");
        timer.Tick+=(_,_)=>RefreshCopy();
        menu.Opening+=(_,_)=>{RefreshCopy();timer.Start();};
        menu.Closed+=(_,_)=>timer.Stop();
        copy.Click+=(_,_)=>Guard(()=>Copy(alternate?path:Path.GetFileName(path)));
        menu.Items.Add(copy);
        Item("Copy without extension",()=>Copy(Path.GetFileNameWithoutExtension(path)));
        return menu;
    }

    private async Task<List<StorageFile>> Collect(string[] paths)
    {
        var result = new List<StorageFile>();
        foreach (var path in paths) result.Add(await StorageFile.GetFileFromPathAsync(path));
        return result;
    }

    private async void Drag(DragStartingEventArgs e,string[] paths)
    {
        var deferral=e.GetDeferral();
        try
        {
            e.AllowedOperations=DataPackageOperation.Copy;
            e.Data.SetStorageItems(await Collect(paths),true);
        }
        catch(Exception ex) { e.Cancel=true; status.Text=ex.Message; }
        finally { deferral.Complete(); }
    }

    private void Basket()
    {
        heading.Text="File basket";
        var callout = new StackPanel { Spacing=5 };
        callout.Children.Add(new TextBlock { Text="Drop files from any folder", FontSize=17,
            FontWeight=Microsoft.UI.Text.FontWeights.SemiBold });
        callout.Children.Add(Note("Drag all into a message, or copy the files together. Removing an item leaves the original in place."));
        var zone = new Border { Padding=new Thickness(20), CornerRadius=new CornerRadius(12),
            Background=new SolidColorBrush(global::Windows.UI.Color.FromArgb(26,255,255,255)),
            Child=callout };
        Accept(zone);
        body.Children.Add(zone);
        heading.Text = "File basket  ·  "+basket.Count;
        var drag=Btn("Drag all",()=>status.Text="Hold and drag this button onto a drop target.");
        drag.CanDrag=true;
        drag.DragStarting+=(_,e)=>Drag(e,basket.ToArray());
        drag.IsEnabled=basket.Count>0;
        var share = Btn("Share…",()=>((App)Application.Current).ShareFiles(basket.ToArray(), this));
        share.IsEnabled = basket.Count > 0;
        body.Children.Add(Row(drag,share,Btn("Copy files",()=>Run(async()=>{
            if (basket.Count==0) return;
            var data=new DataPackage();
            data.SetStorageItems(await Collect(basket.ToArray()),true);
            Clipboard.SetContent(data);
            status.Text="Ready to paste into apps that accept files.";
        })),Btn("Clear basket",()=>{basket.Clear();ShowPage("Basket");})));
        foreach (var path in basket)
        {
            var row = new Grid { ColumnSpacing=12, Padding=new Thickness(12,10,12,10),
                CornerRadius=new CornerRadius(10),
                Background=new SolidColorBrush(global::Windows.UI.Color.FromArgb(13,255,255,255)) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
            row.Children.Add(new FontIcon { Glyph="\uE8A5", FontSize=20 });
            var name = new StackPanel { Spacing=3 };
            name.Children.Add(new TextBlock { Text=Path.GetFileName(path), TextTrimming=TextTrimming.CharacterEllipsis,
                FontWeight=Microsoft.UI.Text.FontWeights.SemiBold });
            name.Children.Add(new TextBlock { Text=Path.GetDirectoryName(path)??"", Opacity=.7, FontSize=12,
                TextTrimming=TextTrimming.CharacterEllipsis });
            Grid.SetColumn(name,1);
            row.Children.Add(name);
            var more = new Button { Content="•••", Flyout=FileMenu(path) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more,"Actions for "+Path.GetFileName(path));
            ToolTipService.SetToolTip(more,"Share, show in Explorer or copy a path");
            ToolTipService.SetToolTip(more,"File actions");
            Grid.SetColumn(more,2);
            row.Children.Add(more);
            var remove=Btn("Remove",()=>{basket.Remove(path); ShowPage("Basket");});
            Grid.SetColumn(remove,3);
            row.Children.Add(remove);
            row.ContextFlyout=FileMenu(path);
            name.CanDrag=true;
            name.DragStarting+=(_,e)=>Drag(e,[path]);
            body.Children.Add(row);
        }
    }

    public void AddFromSearch(string path)
    {
        Add(path);
        status.Text=addCount.Text;
    }

    private async Task PasteFiles(string directory,bool move)
    {
        var clip=Clipboard.GetContent();
        if(!clip.Contains(StandardDataFormats.StorageItems))throw new IOException("Copy files first.");
        var items=await clip.GetStorageItemsAsync();
        if(items.Count==0 || items.Any(x=>x is not StorageFile || !File.Exists(x.Path)))
            throw new IOException("Choose local files only.");
        var plan=items.Select(x=>(From:x.Path,To:Path.Combine(directory,Path.GetFileName(x.Path)))).ToList();
        if(plan.Any(x=>File.Exists(x.To)||Directory.Exists(x.To)) ||
            plan.Select(x=>x.To).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=plan.Count)
            throw new IOException("A name conflicts. Nothing moved.");
        if(!move)
        {
            var dest=await StorageFolder.GetFolderFromPathAsync(directory);
            int copied=0;
            try
            {
                foreach(var f in items.Cast<StorageFile>())
                {
                    await f.CopyAsync(dest,f.Name,NameCollisionOption.FailIfExists);
                    copied++;
                }
            }
            catch(Exception ex){status.Text=$"Copied {copied} of {items.Count}: {ex.Message}";return;}
            if(page=="Files" && directory==folder)Browse(folder);
            status.Text=$"Copied {copied} files.";
            return;
        }
        var dlg=new ContentDialog{Title="Move originals?",XamlRoot=body.XamlRoot,PrimaryButtonText="Move",CloseButtonText="Cancel",
            Content=new ScrollViewer{MaxHeight=270,Content=Note("To "+directory+Environment.NewLine+string.Join(Environment.NewLine,plan.Select(x=>x.From)))}};
        if(await dlg.ShowAsync()!=ContentDialogResult.Primary)return;
        int moved=0;
        foreach(var pair in plan)
        {
            try { await Task.Run(()=>File.Move(pair.From,pair.To,false)); }
            catch(Exception ex){status.Text=$"Moved {moved} of {plan.Count}. Stopped at {pair.From}: {ex.Message}";return;}
            TrackMove(pair.From,pair.To);
            UpdateCollectedPath(pair.From,pair.To);
            moved++;
        }
        if(page=="Files" && directory==folder)Browse(folder);
        status.Text=$"Moved {moved} files.";
    }

    private sealed record SearchPin(string Root,string Pattern,int Days);
    private void SmartFolders()
    {
        int token=++generation;
        dwell.Stop();
        body.Children.Clear();
        body.KeyboardAccelerators.Clear();
        heading.Text="Smart folders";
        string file=Path.ChangeExtension(Storage,"searches.json");
        var pins=File.Exists(file)?System.Text.Json.JsonSerializer.Deserialize<List<SearchPin>>(File.ReadAllText(file))??[]:new List<SearchPin>();
        void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file,System.Text.Json.JsonSerializer.Serialize(pins));
            SmartFolders();
        }
        var pattern=new TextBox{Text="*.pdf",Width=160};
        var days=new ComboBox{ItemsSource=new[]{"Any date","Last 24 hours","Last 7 days","Last 30 days"},SelectedIndex=2};
        body.Children.Add(Note("Match files in "+folder+" by name and last edit. Open a pin to refresh."));
        body.Children.Add(Row(Btn("Back",()=>Browse(folder)),pattern,days,Btn("Pin",()=>{
            var pin=new SearchPin(folder,pattern.Text.Trim(),new[]{0,1,7,30}[days.SelectedIndex]);
            if(pin.Pattern.Length==0||pin.Pattern.IndexOfAny(['/',(char)92])>=0) throw new IOException("Use a filename pattern like *.pdf");
            if(!pins.Contains(pin)) pins.Add(pin);
            Save();
        })));
        var results=new StackPanel{Spacing=5};
        int search=0;
        foreach(var pin in pins)
        {
            string title=pin.Pattern+" · "+(pin.Days==0?"Any date":pin.Days+"d")+" · "+pin.Root;
            var open=Btn(title,()=>Run(async()=>{
                int request=++search;
                var now=DateTime.UtcNow;
                var paths=await Task.Run(()=>Directory.EnumerateFiles(pin.Root)
                    .Where(p=>ConvenienceRules.Matches(p,pin.Pattern,pin.Days,File.GetLastWriteTimeUtc(p),now))
                    .OrderByDescending(File.GetLastWriteTimeUtc).Take(200).ToList());
                if(token!=generation||request!=search)return;
                results.Children.Clear();
                results.Children.Add(Note(title+" · "+paths.Count+" shown (max 200)"));
                foreach(var p in paths){
                    var row=Btn(Path.GetFileName(p),()=>ShowPage("Files",file:p));
                    row.ContextFlyout=FileMenu(p);
                    results.Children.Add(row);
                }
            }));
            open.MaxWidth=465;
            ToolTipService.SetToolTip(open,title);
            body.Children.Add(Row(Btn("Unpin",()=>{pins.Remove(pin);Save();}),open));
        }
        body.Children.Add(results);
    }

    private void Paste(string directory)
    {
        if (body.XamlRoot == null) return;
        var clip=Clipboard.GetContent();
        if (!clip.Contains(StandardDataFormats.Bitmap)) { status.Text="Copy an image first.";return; }
        var name=new TextBox { Text="Screenshot "+DateTime.Now.ToString("yyyy-MM-dd HHmmss") };
        var dialog=new ContentDialog { XamlRoot=body.XamlRoot, Title="Save clipboard image",Content=name,
            PrimaryButtonText="Save PNG",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Primary };
        dialog.Opened+=(_,_)=>{name.Focus(FocusState.Programmatic);name.SelectAll();};
        Run(async()=>{
            if (await dialog.ShowAsync()!=ContentDialogResult.Primary) return;
            string dest=Path.Combine(directory,DesktopRules.PngName(name.Text));
            using var source=await (await clip.GetBitmapAsync()).OpenReadAsync();
            using var bitmap=await (await BitmapDecoder.CreateAsync(source)).GetSoftwareBitmapAsync();
            using var memory=new InMemoryRandomAccessStream();
            var encoder=await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId,memory);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync();
            memory.Seek(0);
            using var input=memory.AsStreamForRead();
            await using(var output=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true))
                await input.CopyToAsync(output);
            if (page=="Files" && directory==folder) Browse(folder);
            status.Text="Saved "+dest;
        });
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid id,uint flags,nint token,out nint result);
    private static string Downloads()
    {
        Guid key=new("374DE290-123F-4565-9164-39C4925E467B");
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(in key,0,0,out var ptr));
        try { return Marshal.PtrToStringUni(ptr)!; }
        finally { Marshal.FreeCoTaskMem(ptr); }
    }

    private static string? Host(string path)
    {
        try
        {
            using var input=new StreamReader(path+":Zone.Identifier");
            foreach (var i in Enumerable.Range(0,16))
            {
                if (input.ReadLine() is not string line) break;
                if (line.StartsWith("HostUrl=",StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(line[8..],UriKind.Absolute,out var uri)) return uri.Host;
            }
        }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
        return null;
    }

    private async Task Preview()
    {
        int token=generation;
        heading.Text="Sort downloads";
        string root=Downloads();
        body.Children.Add(Note(root+" · Suggestions use filename, type and origin when available. Originals move only after approval."));
        var files=await Task.Run(()=>new DirectoryInfo(root).EnumerateFiles()
            .Where(f=>(f.Attributes & (FileAttributes.ReparsePoint|FileAttributes.Hidden|FileAttributes.System))==0)
            .OrderByDescending(f=>f.LastWriteTimeUtc).Take(150)
            .Select(f=>(File:f,Origin:Host(f.FullName))).ToList());
        if (token!=generation) return;
        var plans=new List<(CheckBox Box,string Path,string Dest,long Length,DateTime Changed)>();
        var apply=Btn("Move selected",()=>
        {
            var batch=new List<(string From,string To,long Size,DateTime Modified)>();
            int moved=0, skipped=0;
            foreach (var plan in plans.Where(x=>x.Box.IsChecked==true))
            {
                try
                {
                    var src=new FileInfo(plan.Path);
                    if (!src.Exists || src.Length!=plan.Length || src.LastWriteTimeUtc!=plan.Changed ||
                        src.Attributes.HasFlag(FileAttributes.ReparsePoint)) { skipped++;continue; }
                    var dir=Directory.CreateDirectory(Path.GetDirectoryName(plan.Dest)!);
                    if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) { skipped++;continue; }
                    File.Move(plan.Path,plan.Dest,false);
                    batch.Add((plan.Dest,plan.Path,plan.Length,plan.Changed));
                    UpdateCollectedPath(plan.Path,plan.Dest);
                    moved++;
                }
                catch(Exception) { skipped++; }
            }
            if(batch.Count>0)ChangeHistory.Session.Add($"download sort ({batch.Count})",()=>{
                int restored=0;
                foreach(var item in batch)
                {
                    try
                    {
                        if(!EverydayRules.CanRestore(item.From,item.To,item.Size,item.Modified))continue;
                        File.Move(item.From,item.To,false);
                        UpdateCollectedPath(item.From,item.To);
                        restored++;
                    }catch(IOException){}catch(UnauthorizedAccessException){}
                }
                return restored==batch.Count;
            });
            ShowPage("Sort");
            status.Text=$"{moved} moved · {skipped} skipped";
        });
;
        apply.IsEnabled=false;
        void UpdateSelection()
        {
            int count=plans.Count(x=>x.Box.IsChecked==true);
            apply.Content=count==0 ? "Move selected" : $"Move selected ({count})";
            apply.IsEnabled=count>0;
        }
        body.Children.Add(Row(apply,Note("Use Undo above to reverse the last sort.")));
        foreach(var (file,origin) in files)
        {
            string category=DesktopRules.Category(file.Name,origin);
            if(category.Length==0) continue;
            string dest=Path.Combine(root,category,file.Name);
            var check=new CheckBox { Content=Note(file.Name+"   →   "+category+"\\"+file.Name+
                (string.IsNullOrEmpty(origin)?"":"  ·  "+origin)) };
            if(File.Exists(dest)) { check.IsEnabled=false; check.Content=Note(file.Name+"   ·   Destination exists"); }
            check.Click+=(_,_)=>UpdateSelection();
            plans.Add((check,file.FullName,dest,file.Length,file.LastWriteTimeUtc));
            body.Children.Add(check);
        }
        body.Children.Add(Note($"{plans.Count} suggestions from the newest 150 files"));
    }

    private void Park()
    {
        heading.Text="Park a window";
        string title=DesktopTools.Caption(target);
        var appName=new TextBox { Header="Notification sender (exact display name, optional)",Text=DesktopTools.Name(target) };
        var phrase=new TextBox { Header="Completion phrase",Text="100%",MaxLength=100 };
        body.Children.Add(Note(title.Length>0?title:"Open Spotlight from the app you want to park."));
        body.Children.Add(Note($"{DesktopTools.Count} parked this session"));
        body.Children.Add(Note("Minimize until the title or a new notification from this sender contains the phrase. Windows notification access is required for alerts. Restore manually to cancel."));
        body.Children.Add(phrase);
        body.Children.Add(appName);
        body.Children.Add(Row(Btn("Park",()=>{
            DesktopTools.Park(target,appName.Text,phrase.Text);
            status.Text="Parked. You can close this panel.";
        }),Btn("Restore all",()=>{ DesktopTools.Check(true); status.Text="Parking stopped."; })));
    }

    private void Welcome()
    {
        heading.Text = "Welcome to Nectar";
        body.Children.Add(Note("Your Dock, notch and Windows search are ready. Choose what you want to explore; services and gestures are optional."));
        void Step(string title, string detail, string action, Action run)
        {
            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            panel.Children.Add(Note(detail));
            panel.Children.Add(Btn(action, run));
            body.Children.Add(new Border { Padding = new Thickness(14), CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(22,255,255,255)), Child = panel });
        }
        Step("Find anything", "Press the Windows key to find apps, windows, files and Nectar actions. Browse shows available commands.",
            "Open search", () => ((App)Application.Current).ShowSpotlight("? "));
        Step("Make Nectar yours", "Hold a Dock icon to see its windows; try pointer gestures and choose shortcuts.",
            "Practice gestures", () => ShowPage("Tour"));
        Step("Connect your devices", "Set up BlueBubbles, Find My, AirDrop, lighting and fan control only if you use them.",
            "Integration setup", () => ((App)Application.Current).OpenSetup());
        body.Children.Add(Row(Btn("All shortcuts", () => ShowPage("Keys")), Btn("Done", Close)));
    }

    private void Tour()
    {
        heading.Text = "Try two gestures";
        var sample = Btn("Hold Notes", () => { });
        var progress = new ProgressBar { Maximum = 440, Width = 104, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
        var holdHint = Note("Hold for half a second to see an app’s windows.");
        var shakeHint = Note("Move the pointer quickly left and right here to find it.");
        var detector = new ShakeShelfEngine(3, 540, 36, 1600);
        var clock = new Stopwatch();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(32) };
        bool held = false, found = false;

        void StopHold()
        {
            timer.Stop();
            clock.Reset();
            if (!held) progress.Value = 0;
        }
        void StartHold()
        {
            if (held || timer.IsEnabled) return;
            clock.Restart();
            timer.Start();
        }
        void Reset()
        {
            held = found = false;
            StopHold();
            detector = new ShakeShelfEngine(3, 540, 36, 1600);
            sample.Content = "Hold Notes";
            holdHint.Text = "Hold for half a second to see an app’s windows.";
            shakeHint.Text = "Move the pointer quickly left and right here to find it.";
            status.Text = "";
        }
        void Report()
        {
            status.Text = held && found ? "Both complete. Try these on your desktop." :
                held ? "1 of 2 complete. Try the pointer next." : "1 of 2 complete. Try holding Notes.";
        }
        timer.Tick += (_, _) =>
        {
            if (!sample.IsLoaded) { StopHold(); return; }
            progress.Value = Math.Min(progress.Maximum, clock.ElapsedMilliseconds);
            if (progress.Value < progress.Maximum) return;
            held = true;
            StopHold();
            sample.Content = "✓  Notes";
            holdHint.Text = "▤ Draft     ▤ Ideas     ▤ Lists    ·    Hold an app on the Dock to pick a window.";
            Report();
        };
        sample.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) =>
        {
            if (e.GetCurrentPoint(sample).Properties.IsLeftButtonPressed) StartHold();
        }), true);
        sample.AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => StopHold()), true);
        sample.AddHandler(UIElement.KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler((_, e) =>
        {
            if (e.Key == global::Windows.System.VirtualKey.Space) StartHold();
        }), true);
        sample.AddHandler(UIElement.KeyUpEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler((_, e) =>
        {
            if (e.Key == global::Windows.System.VirtualKey.Space) StopHold();
        }), true);
        sample.PointerExited += (_, _) => StopHold();
        sample.PointerCanceled += (_, _) => StopHold();
        sample.PointerCaptureLost += (_, _) => StopHold();
        sample.LostFocus += (_, _) => StopHold();
        sample.Unloaded += (_, _) => StopHold();

        var practice = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(14),
            Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(26,255,255,255)), Child = shakeHint, MinHeight = 58 };
        practice.PointerMoved += (_, e) =>
        {
            var pos = e.GetCurrentPoint(practice).Position;
            if (!found && detector.RecordSample((int)pos.X, (int)pos.Y, Environment.TickCount64, true))
            {
                found = true;
                shakeHint.Text = "◎  Pointer found. Shake while dragging a file to open the file ring.";
                Report();
            }
        };
        practice.PointerExited += (_, _) => detector.Reset();
        body.Children.Add(Row(sample, progress, Btn("Try again", Reset)));
        body.Children.Add(holdHint);
        body.Children.Add(practice);
        body.Children.Add(Note("Practice is a preview. These optional switches change your desktop immediately."));
        foreach (var id in new[] { 5, 8, 10 }) body.Children.Add(GestureChoice(id));
    }

    private CheckBox GestureChoice(int id)
    {
        string title=EverydayRules.GestureTitle(id);
        var toggle=new CheckBox{Content=new TextBlock{Text=title,TextWrapping=TextWrapping.Wrap},IsChecked=DesktopTools.Flag(id)};
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle,title);
        void Set(bool on)
        {
            bool before=DesktopTools.Flag(id);
            if(before==on)return;
            try
            {
                DesktopTools.Configure(id,on);
                toggle.IsChecked=on;
                if(id!=9)ChangeHistory.Session.Add(title,()=>{
                    if(DesktopTools.Flag(id)!=on)return false;
                    DesktopTools.Configure(id,!on);
                    return true;
                });
                status.Text=on?"Enabled · "+title:"Disabled · "+title;
                if(page=="Keys")CheckKeys();
            }
            catch(Exception ex){toggle.IsChecked=before;status.Text=ex.Message;}
        }
        toggle.Click+=(_,_)=>Set(toggle.IsChecked==true);
        var menu=new MenuFlyout();
        var reset=new MenuFlyoutItem{Text=id==9?"Disable and clear saved levels":"Reset to off"};
        reset.Click+=(_,_)=>Set(false);
        menu.Items.Add(reset);
        var practice=new MenuFlyoutItem{Text="Try gesture examples"};
        practice.Click+=(_,_)=>ShowPage("Tour");
        menu.Items.Add(practice);
        toggle.ContextFlyout=menu;
        return toggle;
    }

    private void Keys()
    {
        heading.Text="Shortcuts, gestures & Explorer";
        body.Children.Add(Note("Choose the gestures you want. Hold the keys to try them, or use Undo to reverse a recent change."));
        choices.Clear();
        foreach(int id in new[]{1,0,2,3,4,5,6,7,8,9,10})
        {
            var toggle=GestureChoice(id);
            choices[id]=toggle;
            body.Children.Add(toggle);
        }
        body.Children.Add(new TextBlock{Text="Check shortcut conflicts",FontSize=18});
        var registrations = Note("Check active Alt shortcuts against Windows. Other apps’ in-window shortcuts require a list below.");
        body.Children.Add(Btn("Check Windows shortcuts", () => registrations.Text = DesktopTools.CheckWindowsShortcuts()));
        body.Children.Add(registrations);
        body.Children.Add(Note("Paste CSV rows or import a local file. Use app.exe,shortcut,action or * for all apps. Switch apps to check their shortcuts."));
        body.Children.Add(bindings);
        body.Children.Add(Row(Btn("Import CSV",()=>Run(async()=>{
            var picker=new FileOpenPicker();
            InitializeWithWindow.Initialize(picker,WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".csv");
            if(await picker.PickSingleFileAsync() is StorageFile file)
            {
                if ((await file.GetBasicPropertiesAsync()).Size>262144) throw new IOException("Limit CSV to 256 KB.");
                bindings.Text=await FileIO.ReadTextAsync(file);
            }
        })),Btn("Save locally",()=>{
            Directory.CreateDirectory(Path.GetDirectoryName(Storage)!);
            File.WriteAllText(Storage,bindings.Text);
            status.Text="Bindings saved.";
        })));
        body.Children.Add(conflicts);
        CheckKeys();
    }

    public void Follow(nint hwnd)
    {
        if(page!="Keys" || DesktopTools.Name(hwnd)=="") return;
        target=hwnd;
        CheckKeys();
    }

    private void CheckKeys()
    {
        string app=DesktopTools.Name(target);
        var hits=DesktopRules.Conflicts(bindings.Text,app,DesktopTools.Bindings()).ToArray();
        conflicts.Text=(app.Length==0?"Global":app)+"  ·  "+hits.Length+" matching bindings\n"+string.Join("\n",hits.Take(12));
    }
}
