using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Concurrent;

namespace SSDRescue;

public sealed class MainForm : Form
{
    private readonly TextBox _source=new(){Dock=DockStyle.Fill};
    private readonly TextBox _target=new(){Dock=DockStyle.Fill};
    private readonly TextBox _taskName=new(){Dock=DockStyle.Fill};
    private readonly ComboBox _tasks=new(){DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};
    private readonly Label _status=new(){Text="请选择或创建任务",AutoSize=true};
    private readonly Label _current=new(){Text="当前文件：—",AutoSize=true};
    private readonly Label _counts=new(){Text="",AutoSize=true};
    private readonly ProgressBar _progress=new(){Dock=DockStyle.Fill,Minimum=0,Maximum=100,Style=ProgressBarStyle.Continuous};
    private readonly Label _progressText=new(){Dock=DockStyle.Fill,Text="总体进度：0%",TextAlign=ContentAlignment.MiddleLeft,Font=new Font(SystemFonts.DefaultFont,FontStyle.Bold)};
    private readonly RichTextBox _log=new(){Dock=DockStyle.Fill,ReadOnly=true};
    private readonly DataGridView _files=new(){Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,AutoGenerateColumns=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,RowHeadersVisible=false};
    private readonly Button _start=new(){Text="开始 / 继续",AutoSize=true};
    private readonly Button _pause=new(){Text="暂停",AutoSize=true,Enabled=false};
    private TaskCatalog _catalog;
    private string _catalogRoot;
    private string? _selectedId;
    private TaskDatabase? _activeTaskDb;
    private CancellationTokenSource? _cts;
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 500 };
    private readonly ConcurrentQueue<string> _pendingLogs = new();
    private readonly Dictionary<int, List<RescueFile>> _filePages = new();
    private readonly Queue<int> _filePageOrder = new();
    private readonly HashSet<int> _loadingFilePages = new();
    private const int FilePageSize = TaskDatabase.FilePageSize;
    private string? _pendingCurrent;
    private DateTime _lastCounterRefresh = DateTime.MinValue;
    private bool _isCopying;
    private int _counterRefreshRunning;
    private string? _activeLogPath;
    private readonly object _logFileLock = new();

    public MainForm()
    {
        Text="SSD-Rescue V3.1 - 分段数据抢救"; Width=1120; Height=780; MinimumSize=new Size(900,650);
        _catalogRoot=ResolveStorageRoot();
        _catalog=new TaskCatalog(_catalogRoot);
        BuildUi();
        _uiTimer.Tick += (_, _) => DrainUiUpdates();
        _uiTimer.Start();
        RefreshTasks();
        FormClosing+=OnClosing;
        Shown+=async(_,_)=>
        {
            _status.Text = _tasks.Items.Count > 0 ? "请选择任务继续。" : "请选择或创建任务";
            await Task.CompletedTask;
        };
    }

    private void BuildUi()
    {
        // Keep the original full-width file/log panes. Only the progress area is compact.
        var root=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(10),ColumnCount=2,RowCount=11};
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,105));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,36));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,34));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,34));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,34));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,42));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,28));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,26));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,28));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,22)); // percentage label above the bar
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,32)); // 32px progress bar
        root.RowStyles.Add(new RowStyle(SizeType.Percent,100)); // file list and log share remaining height

        root.Controls.Add(new Label{Text="任务列表",AutoSize=true,Anchor=AnchorStyles.Left},0,0);root.Controls.Add(_tasks,1,0);
        root.Controls.Add(new Label{Text="任务名称",AutoSize=true,Anchor=AnchorStyles.Left},0,1);root.Controls.Add(_taskName,1,1);
        root.Controls.Add(new Label{Text="源目录",AutoSize=true,Anchor=AnchorStyles.Left},0,2);root.Controls.Add(_source,1,2);
        root.Controls.Add(new Label{Text="目标目录",AutoSize=true,Anchor=AnchorStyles.Left},0,3);root.Controls.Add(_target,1,3);

        var actions=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false};
        var pickSource=new Button{Text="选择源目录",AutoSize=true};var pickTarget=new Button{Text="选择目标目录",AutoSize=true};
        var create=new Button{Text="创建新任务",AutoSize=true};var rename=new Button{Text="重命名任务",AutoSize=true};
        var delete=new Button{Text="删除任务记录",AutoSize=true};var cleanDelete=new Button{Text="删除任务并清理未完成临时文件",AutoSize=true};
        var storage=new Button{Text="数据保存位置…",AutoSize=true};var rescan=new Button{Text="重新扫描磁盘",AutoSize=true};
        var maintenance=new Button{Text="重试 / 数据库维护…",AutoSize=true};
        pickSource.Click+=(_,_)=>PickFolder(_source,"选择要抢救的源目录");pickTarget.Click+=(_,_)=>PickFolder(_target,"选择备份目标目录");
        create.Click+=(_,_)=>CreateTask();rename.Click+=(_,_)=>RenameTask();delete.Click+=(_,_)=>DeleteTask(false);cleanDelete.Click+=(_,_)=>DeleteTask(true);
        storage.Click+=(_,_)=>ChooseStorage();rescan.Click+=(_,_)=>RunRescan();
        maintenance.Click+=(_,_)=>ShowMaintenanceDialog();
        actions.Controls.AddRange([pickSource,pickTarget,create,rename,delete,cleanDelete,storage,rescan,maintenance,_start,_pause]);

        // Restore the start/pause event handlers from the working original V3.
        _start.Click+=async(_,_)=>await StartAsync();
        _pause.Click+=(_,_)=>_cts?.Cancel();

        root.Controls.Add(actions,0,4);root.SetColumnSpan(actions,2);
        root.Controls.Add(_status,0,5);root.SetColumnSpan(_status,2);
        root.Controls.Add(_current,0,6);root.SetColumnSpan(_current,2);
        root.Controls.Add(_counts,0,7);root.SetColumnSpan(_counts,2);

        _progressText.Text="总体进度：0%";
        root.Controls.Add(_progressText,0,8);root.SetColumnSpan(_progressText,2);
        _progress.Dock=DockStyle.Fill;
        root.Controls.Add(_progress,0,9);root.SetColumnSpan(_progress,2);

        var split=new SplitContainer
        {
            Dock=DockStyle.Fill,
            Orientation=Orientation.Horizontal,
            SplitterDistance=165,
            Panel1MinSize=100,
            Panel2MinSize=100,
            FixedPanel=FixedPanel.None
        };
        _files.Columns.Add(new DataGridViewTextBoxColumn{HeaderText="相对路径",Width=520});
        _files.Columns.Add(new DataGridViewTextBoxColumn{HeaderText="大小",Width=100});
        _files.Columns.Add(new DataGridViewTextBoxColumn{HeaderText="状态",Width=100});
        _files.Columns.Add(new DataGridViewTextBoxColumn{HeaderText="SHA-256",AutoSizeMode=DataGridViewAutoSizeColumnMode.Fill});
        _files.VirtualMode = true;
        _files.CellValueNeeded += Files_CellValueNeeded;
        split.Panel1.Controls.Add(_files);
        split.Panel2.Controls.Add(_log);
        root.Controls.Add(split,0,10);root.SetColumnSpan(split,2);
        Controls.Add(root);
        _tasks.SelectedIndexChanged+=async(_,_)=>await LoadSelectedTaskAsync();
    }

    private void PickFolder(TextBox box,string description)
    {
        using var d=new FolderBrowserDialog{Description=description,UseDescriptionForTitle=true};
        if(Directory.Exists(box.Text))d.SelectedPath=box.Text;
        if(d.ShowDialog(this)==DialogResult.OK){box.Text=d.SelectedPath;if(box==_source)_taskName.Text=SuggestTaskName(box.Text);}
    }

    private string SuggestTaskName(string source)
    {
        try
        {
            string full=Path.GetFullPath(source);string root=Path.GetPathRoot(full)??"";
            string display=VolumeIdentity.GetDisplayName(full);
            bool isRoot=string.Equals(Path.TrimEndingDirectorySeparator(full),Path.TrimEndingDirectorySeparator(root),StringComparison.OrdinalIgnoreCase);
            string folder=isRoot?"全盘抢救":new DirectoryInfo(full).Name;
            return $"{display}-{folder}";
        }
        catch{return "数据抢救任务";}
    }

    private void CreateTask()
    {
        if(string.IsNullOrWhiteSpace(_source.Text)||string.IsNullOrWhiteSpace(_target.Text))
        {MessageBox.Show(this,"请分别选择源目录和目标目录。");return;}
        string src,dst,name;
        try{src=Normalize(_source.Text);dst=Normalize(_target.Text);name=_taskName.Text.Trim();}
        catch(Exception ex){MessageBox.Show(this,"请先填写有效的源目录和目标目录。\r\n"+ex.Message);return;}
        if(!Directory.Exists(src)){MessageBox.Show(this,"源目录不存在。");return;}
        if(string.IsNullOrWhiteSpace(name)){name=SuggestTaskName(src);_taskName.Text=name;}
        if(string.IsNullOrWhiteSpace(dst)){MessageBox.Show(this,"请先选择目标目录。");return;}
        if(string.Equals(src,dst,StringComparison.OrdinalIgnoreCase)||IsSubdirectory(dst,src)){MessageBox.Show(this,"目标目录不能与源目录相同，也不能位于源目录内部。");return;}
        try
        {
            Directory.CreateDirectory(dst);uint serial=VolumeIdentity.GetSerial(src);string label=VolumeIdentity.GetVolumeLabel(src);
            string id=_catalog.CreateTask(name,src,dst,serial,label);RefreshTasks(id);Log($"已创建任务：{name}");
        }
        catch(Exception ex){MessageBox.Show(this,"创建任务失败："+ex.Message,"SSD-Rescue",MessageBoxButtons.OK,MessageBoxIcon.Error);}
    }

    private void RenameTask()
    {
        if(_selectedId is null)return;string name=_taskName.Text.Trim();if(name.Length==0){MessageBox.Show(this,"任务名称不能为空。");return;}
        _catalog.Rename(_selectedId,name);RefreshTasks(_selectedId);Log("任务已重命名："+name);
    }

    private async void DeleteTask(bool cleanPartials)
    {
        if(_selectedId is null)return;var task=_catalog.GetTask(_selectedId);if(task is null)return;
        string scope=cleanPartials?"删除任务记录，并尝试删除该任务目标目录中对应的 .partial 未完成文件。":"只删除任务数据库和任务记录。";
        string warning=$"确定删除任务“{task.Name}”吗？\\r\\n\\r\\n源目录：{task.Source}\\r\\n目标目录：{task.Target}\\r\\n\\r\\n{scope}\\r\\n\\r\\n无论哪种操作，都不会删除已完成的备份文件。";
        if(MessageBox.Show(this,warning,"确认删除任务",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        try
        {
            if(cleanPartials)
            {
                string? dbPath=_catalog.GetDatabasePath(task.Id);
                if(dbPath is not null)
                {
                    var db = new TaskDatabase(dbPath);
                    await Task.Run(() =>
                    {
                        const int pageSize = TaskDatabase.FilePageSize;
                        int pageIndex = 0;
                        while (true)
                        {
                            var page = db.GetFilesPage(pageIndex, pageSize);
                            if (page.Count == 0) break;
                            foreach (var f in page)
                            {
                                try
                                {
                                    string p=SafePath.UnderRoot(task.Target,f.RelativePath)+".partial";
                                    if(File.Exists(p))File.Delete(p);
                                }
                                catch(Exception ex){Log("临时文件未能删除："+f.RelativePath+" / "+ex.Message);}
                            }
                            pageIndex++;
                        }
                    });
                }
            }
            _catalog.DeleteTaskRecord(task.Id);Log("任务记录已删除；目标目录中的已完成文件均保留。");RefreshTasks();
        }
        catch(Exception ex){MessageBox.Show(this,"删除任务时发生错误："+ex.Message);}
    }

    private void ChooseStorage()
    {
        var portable=Path.Combine(AppContext.BaseDirectory,"SSDRescueData");
        var appData=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SSDRescue");
        var choice=MessageBox.Show(this,$"当前数据位置：\r\n{_catalogRoot}\r\n\r\n是：切换到软件目录（便携模式）\r\n否：切换到当前用户 AppData\r\n取消：不更改\r\n\r\n注意：切换位置不会自动搬移现有任务。", "任务数据库位置",MessageBoxButtons.YesNoCancel,MessageBoxIcon.Information);
        if(choice==DialogResult.Cancel)return;
        string next=choice==DialogResult.Yes?portable:appData;
        try
        {
            Directory.CreateDirectory(appData);
            File.WriteAllText(Path.Combine(appData,"storage-mode.txt"),choice==DialogResult.Yes?"portable":"appdata",Encoding.UTF8);
            if(string.Equals(Path.GetFullPath(next),Path.GetFullPath(_catalogRoot),StringComparison.OrdinalIgnoreCase))return;
            _catalogRoot=next;_catalog=new TaskCatalog(next);_selectedId=null;RefreshTasks();Log("已切换任务数据库位置："+next);
        }
        catch(Exception ex){MessageBox.Show(this,"无法切换数据保存位置："+ex.Message);}
    }

    private void RefreshTasks(string? selectId=null)
    {
        var list=_catalog.GetTasks();_tasks.BeginUpdate();_tasks.Items.Clear();
        foreach(var t in list)_tasks.Items.Add(new TaskChoice(t.Id,t.Name));
        _tasks.EndUpdate();
        if(selectId is not null){for(int i=0;i<_tasks.Items.Count;i++)if(((_tasks.Items[i] as TaskChoice)?.Id)==selectId){_tasks.SelectedIndex=i;break;}}
        if(_tasks.SelectedIndex<0&&_tasks.Items.Count>0)_tasks.SelectedIndex=0;
        if(_tasks.Items.Count==0){_selectedId=null;_activeTaskDb=null;_activeLogPath=null;_source.Clear();_target.Clear();_taskName.Clear();_files.RowCount=0;_counts.Text="没有任务";}
    }

    private async Task LoadSelectedTaskAsync()
    {
        if(_tasks.SelectedItem is not TaskChoice choice)return;
        var t=_catalog.GetTask(choice.Id);if(t is null)return;
        _selectedId=t.Id;_taskName.Text=t.Name;_source.Text=t.Source;_target.Text=t.Target;
        string selectedTaskId = t.Id;
        _activeTaskDb = null;
        _files.RowCount = 0;
        LoadTaskLog();
        string? dbPath = _catalog.GetDatabasePath(t.Id);
        try
        {
            var loadedDb = dbPath is not null && File.Exists(dbPath)
                ? await Task.Run(() => new TaskDatabase(dbPath))
                : null;
            if (_selectedId != selectedTaskId) return;
            _activeTaskDb = loadedDb;
            await RefreshFileListAsync();
            _ = UpdateCountersAsync();
            _status.Text="已载入任务："+t.Name;
        }
        catch (Exception ex)
        {
            _activeTaskDb = null;
            _status.Text = "载入任务数据库失败";
            Log("载入任务数据库失败：" + ex.Message);
        }
    }

    private async Task RefreshFileListAsync()
    {
        if (_selectedId is null || _activeTaskDb is null) { _files.RowCount = 0; return; }
        string selectedId = _selectedId;
        var db = _activeTaskDb;
        _filePages.Clear(); _filePageOrder.Clear(); _loadingFilePages.Clear();
        int count = await Task.Run(() => db.FileCount);
        if (_selectedId != selectedId || !ReferenceEquals(_activeTaskDb, db)) return;
        _files.RowCount = count;
        _files.Invalidate();
    }

    private void Files_CellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (_selectedId is null || _activeTaskDb is null || e.RowIndex < 0) return;
        int pageIndex = e.RowIndex / FilePageSize;
        if (!_filePages.TryGetValue(pageIndex, out var page))
        {
            if (_loadingFilePages.Add(pageIndex))
                _ = LoadFilePageAsync(pageIndex, _selectedId, _activeTaskDb);
            e.Value = "读取中…";
            return;
        }
        int local = e.RowIndex % FilePageSize;
        if (local >= page.Count) return;
        var f = page[local];
        e.Value = e.ColumnIndex switch
        {
            0 => f.RelativePath,
            1 => FormatSize(f.Length),
            2 => f.Status,
            3 => f.Sha256 ?? "",
            _ => ""
        };
    }

    private async Task LoadFilePageAsync(int pageIndex, string taskId, TaskDatabase db)
    {
        try
        {
            var page = await Task.Run(() => db.GetFilesPage(pageIndex, FilePageSize));
            if (_selectedId != taskId || !ReferenceEquals(_activeTaskDb, db)) return;
            _filePages[pageIndex] = page;
            _filePageOrder.Enqueue(pageIndex);
            while (_filePageOrder.Count > 8)
            {
                int old = _filePageOrder.Dequeue();
                _filePages.Remove(old);
            }
            int first = pageIndex * FilePageSize;
            int last = Math.Min(first + page.Count, _files.RowCount);
            for (int row = first; row < last; row++)
                _files.InvalidateRow(row);
        }
        catch (Exception ex)
        {
            Log("读取文件列表分页失败：" + ex.Message);
        }
        finally
        {
            _loadingFilePages.Remove(pageIndex);
        }
    }

    private async Task StartAsync()
    {
        if(_cts is not null)return;
        if(_selectedId is null){MessageBox.Show(this,"请先创建或选择任务。");return;}
        var task=_catalog.GetTask(_selectedId);string? dbPath=_catalog.GetDatabasePath(_selectedId);if(task is null||dbPath is null)return;
        try
        {
            if(!string.Equals(Normalize(_source.Text),Normalize(task.Source),StringComparison.OrdinalIgnoreCase) ||
               !string.Equals(Normalize(_target.Text),Normalize(task.Target),StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this,"当前输入框中的源目录或目标目录与已保存任务不一致。为避免把任务进度用于另一组路径，请创建新任务，而不要直接修改现有任务路径。","任务路径已固定",MessageBoxButtons.OK,MessageBoxIcon.Warning);
                return;
            }
        }
        catch(Exception ex){MessageBox.Show(this,"任务路径无效："+ex.Message);return;}
        try
        {
            if(!Directory.Exists(task.Source)){MessageBox.Show(this,"源目录当前不可访问。请重新连接原磁盘后再继续。");return;}
            uint serial=VolumeIdentity.GetSerial(task.Source);
            if(task.SourceSerial!=0&&serial!=task.SourceSerial){MessageBox.Show(this,"源卷序列号与创建任务时不一致。为避免盘符被其他磁盘占用，已拒绝读取。","源磁盘身份不匹配",MessageBoxButtons.OK,MessageBoxIcon.Warning);return;}
            if(!Directory.Exists(task.Target))Directory.CreateDirectory(task.Target);
        }
        catch(Exception ex){MessageBox.Show(this,"启动前检查失败："+ex.Message);return;}

        _cts=new CancellationTokenSource();_start.Enabled=false;_pause.Enabled=true;_tasks.Enabled=false;
        CancellationToken token=_cts.Token;
        _isCopying = true;
        try
        {
            var db = _activeTaskDb;
            if (db is null)
            {
                db = await Task.Run(() => new TaskDatabase(dbPath));
                _activeTaskDb = db;
            }
            var engine=new RescueEngine(db);
            engine.Message += Log;
            engine.Current += s => Interlocked.Exchange(ref _pendingCurrent, s);
            if(!db.ScanComplete)
            {
                _status.Text="正在扫描文件清单…";Log("开始扫描源目录："+task.Source);
                ScanResult scanResult = await Task.Run(()=>engine.ScanAsync(task.Source,token),_cts.Token);
                await RefreshFileListAsync();
                if (!scanResult.IsComplete)
                {
                    db.MarkScanComplete(false);
                    _status.Text=$"扫描不完整：{scanResult.IssueCount:N0} 个异常，已停止复制";
                    Log($"扫描未通过：{scanResult.IssueCount:N0} 个路径存在访问异常。异常详情已写入任务数据库和日志；修复权限后再次点击开始会重新扫描。当前不会复制不完整清单。 ");
                    MessageBox.Show(this,
                        $"扫描发现 {scanResult.IssueCount:N0} 个无法访问的路径。\r\n\r\n这些路径已记录，其他可访问目录也已扫描，但为避免漏备份，本次不会开始复制。\r\n\r\n请检查日志中的路径和原因，处理权限问题后再次点击开始重新扫描。",
                        "扫描不完整", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                db.MarkScanComplete(true);
                Log($"文件清单扫描完成：登记 {scanResult.FilesScanned:N0} 个文件；排除卷根系统目录 {scanResult.ExcludedDirectories:N0} 个。");
            }
            _status.Text="正在分段抢救…";
            int retryLimit = db.GetRetryLimit();
            Log($"单区段最大尝试次数：{retryLimit}（包含首次读取）");
            await Task.Run(()=>engine.RunAsync(task.Source,task.Target,retryLimit,token),token);
            try { await Task.Run(() => db.Checkpoint()); } catch (Exception ex) { Log("数据库 WAL checkpoint 提示：" + ex.Message); }
            _isCopying = false;
            _status.Text="本轮处理结束；可检查失败区段并稍后继续。";
        }
        catch(OperationCanceledException){_status.Text="已暂停，区段状态已保存。";Log("已暂停。已验证区段保留，当前未完成区段下次重新读取。");}
        catch(Exception ex){_status.Text="发生错误";Log("程序异常："+ex);}
        finally
        {
            _isCopying = false;
            try { if (_activeTaskDb is not null) await Task.Run(() => _activeTaskDb.Checkpoint()); }
            catch (Exception ex) { Log("数据库 checkpoint 失败：" + ex.Message); }
            _cts.Dispose(); _cts=null; _start.Enabled=true; _pause.Enabled=false; _tasks.Enabled=true;
            await RefreshFileListAsync(); await UpdateCountersAsync();
        }
    }

    private void ShowMaintenanceDialog()
    {
        var maintenanceDb = _activeTaskDb;
        if (maintenanceDb is null) { MessageBox.Show(this, "请先选择任务。"); return; }
        using var dialog = new Form { Text = "重试与数据库维护", Width = 430, Height = 235, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        var label = new Label { Text = "每个区段 / 文件级错误最大尝试次数（区段首次读取计入）：", AutoSize = true, Left = 14, Top = 18 };
        var combo = new ComboBox { Left = 14, Top = 44, Width = 385, DropDownStyle = ComboBoxStyle.DropDownList };
        combo.Items.AddRange(new object[] { "50", "100", "200", "500" }); combo.SelectedItem = maintenanceDb.GetRetryLimit().ToString();
        var save = new Button { Text = "保存重试设置", Left = 14, Top = 82, Width = 120 };
        var reset = new Button { Text = "重新尝试耗尽区段", Left = 145, Top = 82, Width = 150 };
        var check = new Button { Text = "完整性检查", Left = 306, Top = 82, Width = 100 };
        var close = new Button { Text = "关闭", DialogResult = DialogResult.Cancel, Left = 331, Top = 145, Width = 75 };
        save.Click += (_, _) => { if (int.TryParse(combo.SelectedItem?.ToString(), out int n)) { maintenanceDb.SetRetryLimit(n); Log($"已将单区段最大尝试次数设置为 {n}。"); MessageBox.Show(dialog, "设置已保存。", "重试设置"); } };
        reset.Click += (_, _) =>
        {
            if (_cts is not null) { MessageBox.Show(dialog, "请先暂停任务。"); return; }
            if (MessageBox.Show(dialog, "将所有 RetryExhausted 区段和文件级耗尽项目重置为待处理，并将相关尝试计数归零。已验证区段不会重新复制。继续？", "确认重新尝试", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            try { long n = maintenanceDb.ResetExhaustedChunks(); Log($"已重置 {n:N0} 个耗尽项目。"); _ = UpdateCountersAsync(); MessageBox.Show(dialog, $"已重置 {n:N0} 个耗尽项目。再次开始任务即可重试。"); }
            catch (Exception ex) { MessageBox.Show(dialog, "数据库操作失败，状态未确认：" + ex.Message, "数据库错误", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        };
        check.Click += async (_, _) =>
        {
            if (_cts is not null) { MessageBox.Show(dialog, "请先暂停任务，再执行完整性检查。"); return; }
            try { string result = await Task.Run(() => maintenanceDb.IntegrityCheck()); Log("SQLite integrity_check：" + result); MessageBox.Show(dialog, result, "数据库完整性检查", MessageBoxButtons.OK, result == "ok" ? MessageBoxIcon.Information : MessageBoxIcon.Error); }
            catch (Exception ex) { Log("数据库完整性检查失败：" + ex); MessageBox.Show(dialog, ex.Message, "数据库检查失败", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        };
        dialog.Controls.AddRange(new Control[] { label, combo, save, reset, check, close }); dialog.CancelButton = close;
        dialog.ShowDialog(this);
    }

    private async Task UpdateCountersAsync()
    {
        if (_selectedId is null || _activeTaskDb is null) return;
        if (Interlocked.CompareExchange(ref _counterRefreshRunning, 1, 0) != 0) return;
        string taskId = _selectedId;
        var db = _activeTaskDb;
        try
        {
            var c = await Task.Run(() => db.GetCounters());
            if (_selectedId != taskId || !ReferenceEquals(_activeTaskDb, db)) return;
            _counts.Text = $"文件：{c.Verified:N0}/{c.Files:N0} 已验证 | 待处理：{c.Pending:N0} | 文件失败：{c.Failed:N0} | 区段：{c.ChunksVerified:N0}/{c.ChunksTotal:N0} 已验证 | 区段失败：{c.ChunksFailed:N0} | 区段耗尽：{c.ChunksRetryExhausted:N0} | 文件耗尽：{c.FilesRetryExhausted:N0}";
            int percent = c.ChunksTotal == 0 ? (c.Files > 0 && c.Pending == 0 ? 100 : 0) : Math.Clamp((int)(100.0 * c.ChunksVerified / c.ChunksTotal), 0, 100);
            _progress.Value = percent;
            _progressText.Text = $"总体进度：{percent}%";
        }
        catch (Exception ex)
        {
            Log("读取任务统计失败：" + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _counterRefreshRunning, 0);
        }
    }

    private void DrainUiUpdates()
    {
        string? current = Interlocked.Exchange(ref _pendingCurrent, null);
        if (current is not null) _current.Text = "当前文件：" + current;

        int shown = 0;
        while (shown < 100 && _pendingLogs.TryDequeue(out string? line))
        {
            _log.AppendText(line + Environment.NewLine);
            shown++;
        }
        while (_log.Lines.Length > 3000)
        {
            int remove = Math.Min(100, _log.Lines.Length - 3000);
            int end = 0;
            for (int i = 0; i < remove; i++)
            {
                end = _log.Text.IndexOf(Environment.NewLine, end, StringComparison.Ordinal);
                if (end < 0) break;
                end += Environment.NewLine.Length;
            }
            if (end <= 0) break;
            _log.Select(0, end); _log.SelectedText = "";
        }

        if (_isCopying && _cts is not null && (DateTime.UtcNow - _lastCounterRefresh).TotalSeconds >= 15)
        {
            _ = UpdateCountersAsync();
            _lastCounterRefresh = DateTime.UtcNow;
        }
    }

    private void RunRescan()
    {
        try
        {
            using var p=Process.Start(new ProcessStartInfo("diskpart.exe"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true})!;
            p.StandardInput.WriteLine("rescan");p.StandardInput.WriteLine("exit");p.StandardInput.Close();string output=p.StandardOutput.ReadToEnd();p.WaitForExit();Log(output);_status.Text="已请求 Windows 重新扫描磁盘。";
        }
        catch(Exception ex){Log("重新扫描失败："+ex.Message);}
    }

    private void Log(string message)
    {
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
        try
        {
            string? path = _activeLogPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                lock (_logFileLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
                }
            }
        }
        catch { /* Logging must never interrupt data recovery. */ }
        _pendingLogs.Enqueue(line);
        while (_pendingLogs.Count > 5000) _pendingLogs.TryDequeue(out _);
    }

    private void LoadTaskLog()
    {
        if (_selectedId is null) { _activeLogPath = null; return; }
        string dir = Path.Combine(_catalogRoot, "Logs");
        Directory.CreateDirectory(dir);
        _activeLogPath = Path.Combine(dir, _selectedId + ".log");
        _log.Clear();
        if (!File.Exists(_activeLogPath)) return;
        try
        {
            foreach (var line in File.ReadLines(_activeLogPath).TakeLast(1000))
                _log.AppendText(line + Environment.NewLine);
        }
        catch { }
    }
    // Marshal work safely onto the WinForms UI thread. The closing path uses this
    // after the background task has finished and the cancellation source is cleared.
    private void Ui(Action action)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }
        else
        {
            action();
        }
    }

    private void OnClosing(object? sender,FormClosingEventArgs e)
    {
        if(_cts is null){_uiTimer.Stop();_uiTimer.Dispose();return;}e.Cancel=true;_cts.Cancel();_status.Text="正在等待当前磁盘 I/O 安全结束…";_pause.Enabled=false;_start.Enabled=false;
        _=Task.Run(async()=>{while(_cts is not null)await Task.Delay(100);Ui(Close);});
    }

    private static string ResolveStorageRoot()
    {
        string appData=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SSDRescue");
        string modeFile=Path.Combine(appData,"storage-mode.txt");
        string portable=Path.Combine(AppContext.BaseDirectory,"SSDRescueData");
        try
        {
            if(File.Exists(modeFile))
                return string.Equals(File.ReadAllText(modeFile).Trim(),"portable",StringComparison.OrdinalIgnoreCase)?portable:appData;
            if(File.Exists(Path.Combine(portable,"catalog.db")))return portable;
        }
        catch{}
        return appData;
    }

    private static string Normalize(string path)
    {
        string full=Path.GetFullPath(path.Trim());
        string root=Path.GetPathRoot(full)??string.Empty;
        return string.Equals(full,root,StringComparison.OrdinalIgnoreCase)?root:full.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
    }
    private static bool IsSubdirectory(string candidate,string parent){string c=Normalize(candidate)+Path.DirectorySeparatorChar;string p=Normalize(parent)+Path.DirectorySeparatorChar;return c.StartsWith(p,StringComparison.OrdinalIgnoreCase);}
    private static string FormatSize(long n)=>n>=1024L*1024*1024?$"{n/1024.0/1024/1024:0.##} GiB":$"{n/1024.0/1024:0.##} MiB";
    private sealed record TaskChoice(string Id,string Name){public override string ToString()=>Name;}
    private sealed record FileRow(string RelativePath,string LengthText,string Status,string Sha256);
}
