using Windows.Devices.Bluetooth;
using Windows.Networking.Sockets;
using Microsoft.Win32;
using Microsoft.VisualBasic;
using Windows.Security.Credentials;

class Tray : ApplicationContext
{
    readonly RegistryKey settings=Registry.CurrentUser.CreateSubKey(@"Software\StrataBluetooth");
    readonly NotifyIcon icon=new(){Icon=SystemIcons.Application,Visible=true,Text="Strata Bridge"};
    readonly Control ui=new();
    readonly ToolStripMenuItem state=new("正在注册服务");
    readonly ToolStripMenuItem delivery=new("暂无消息回执");
    readonly AgentRuntime agent;
    readonly System.Windows.Forms.Timer expiry=new(){Interval=60000};
    readonly ToolStripMenuItem model=new("模型未查询");
    readonly ToolStripMenuItem bluetooth=new("启用蓝牙连接"){CheckOnClick=true};
    BluetoothEndpoint? endpoint;
    CancellationTokenSource? active;
    string? peer;
    readonly Dictionary<string,string> shares;
    readonly ToolStripMenuItem allDrives=new("允许完全访问 · 所有固定盘（只读）");
    const string Vault="StrataBluetooth";
    int Port => (int)(settings.GetValue("Port")??0);
    Strata CreateApi(Action<string> status){
        var path=settings.GetValue("HostExecutable") as string;
        return new Strata(Port,Key(),status,resolve:path==null?null:()=>HostPort.Resolve(path),hostExecutable:path);
    }
    string Key(){
        try{var c=new PasswordVault().Retrieve(Vault,"local");c.RetrievePassword();return c.Password;}
        catch{return "";}
    }
    public Tray(){
        ui.CreateControl();
        var menu=icon.ContextMenuStrip=new ContextMenuStrip();
        var roots=new Dictionary<string,string>();
        var folders=new ToolStripMenuItem("手机 · 电脑文件");
        var fixedItems=new List<ToolStripMenuItem>();
        var shareKeys=new List<string>();
        var drives=DriveInfo.GetDrives().Where(d=>d.DriveType==DriveType.Fixed && d.IsReady)
            .Select(d=>d.RootDirectory.FullName).ToArray();
        void RefreshAll(){
            allDrives.Checked=drives.Length>0 && drives.All(d=>roots.Values.Contains(d,StringComparer.OrdinalIgnoreCase));
        }
        allDrives.Click+=(_,_)=>{
            if(settings.GetValue("Device") is not string bound){MessageBox.Show("请先绑定手机。");return;}
            bool grant=!allDrives.Checked;
            var prompt=grant
                ? $"允许已绑定手机读取和下载 {string.Join("、",drives)} 中可访问的非系统文件？包括个人文档。不会开放写入或删除。"
                : "停止共享所有固定盘？单独添加的目录仍保留。";
            if(MessageBox.Show(prompt+"\n将断开蓝牙使范围立即生效。电脑 MCP 有独立的只读范围。","文件访问审批",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            foreach(var drive in drives){
                var alias=drive[0]+" 盘";
                var key="PhoneDrive"+drive[0];
                if(grant){
                    roots[alias]=drive;
                    settings.SetValue(key+"Path",drive);
                    settings.SetValue(key,bound);
                }else{
                    roots.Remove(alias);
                    settings.DeleteValue(key,false);
                    settings.DeleteValue(key+"Path",false);
                }
                fixedItems.Single(i=>i.ToolTipText==drive && i.Text=="长期共享 "+alias).Checked=grant;
            }
            RefreshAll();
            active?.Cancel();
        };
        fixedItems.Add(allDrives);
        folders.DropDownItems.Add(allDrives);
        void Offer(string alias,string path,string key){
            shareKeys.Add(key);
            var item=new ToolStripMenuItem("长期共享 "+alias){ToolTipText=path};
            if(settings.GetValue("Device") is string device && settings.GetValue(key) as string==device &&
               settings.GetValue(key+"Path") as string==path){
                roots.Add(alias,path);
                item.Checked=true;
            }
            item.Click+=(_,_)=>{
                if(item.Checked){
                    settings.DeleteValue(key,false);
                    settings.DeleteValue(key+"Path",false);
                    roots.Remove(alias);
                }else{
                    if(settings.GetValue("Device") is not string bound){MessageBox.Show("请先绑定手机。");return;}
                    if(!Directory.Exists(path)||roots.Count>=20||roots.ContainsKey(alias)){
                        MessageBox.Show("目录不可用、名称重复或共享数量已达上限。");return;
                    }
                    if(MessageBox.Show($"允许已绑定手机浏览和下载此目录内的文件？\n{path}","长期共享",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
                    settings.SetValue(key+"Path",path);
                    settings.SetValue(key,bound);
                    roots.Add(alias,path);
                }
                item.Checked=!item.Checked;
                RefreshAll();
                active?.Cancel();
            };
            fixedItems.Add(item);
            folders.DropDownItems.Add(item);
        }
        if(Environment.GetEnvironmentVariable("STRATA_WORKSPACE",EnvironmentVariableTarget.User) is {Length:>0} workspace)
            Offer("StrataWorkspace",workspace,"PhoneWorkspace");
        Offer("Shared",Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"StrataBluetooth","Shared"),"PhoneShared");
        foreach(var drive in drives)Offer(drive[0]+" 盘",drive,"PhoneDrive"+drive[0]);
        RefreshAll();
        folders.DropDownItems.Add("添加临时目录",null,(_,_)=>{
            using var dlg=new FolderBrowserDialog();
            if(dlg.ShowDialog()!=DialogResult.OK||roots.Count>=20)return;
            var alias=Interaction.InputBox("手机上显示的名称","共享目录",Path.GetFileName(dlg.SelectedPath)).Trim();
            if(alias.Length is 0 or >40||!roots.TryAdd(alias,dlg.SelectedPath))return;
            active?.Cancel();
            var item=new ToolStripMenuItem("撤销 "+alias);
            item.Click+=(_,_)=>{roots.Remove(alias);active?.Cancel();folders.DropDownItems.Remove(item);};
            folders.DropDownItems.Add(item);
        });
        this.shares=roots;
        menu.Items.Add(folders);
        bluetooth.Checked=(int)(settings.GetValue("BluetoothEnabled")??1)!=0;
        bluetooth.Click+=(_,_)=>{
            settings.SetValue("BluetoothEnabled",bluetooth.Checked?1:0);
            ConfigureBluetooth();
        };
        menu.Items.Add(bluetooth);
        menu.Items.Add(state);
        menu.Items.Add(model);
        menu.Items.Add(delivery);
        agent=new(text=>{
            TraceStage("delivery "+text);
            if(!ui.IsDisposed)ui.BeginInvoke(()=>delivery.Text="消息 "+text);
        },TraceStage);
        agent.Contexts.Bind(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StrataBluetooth","Contexts"),settings.GetValue("Device") as string??"",TraceStage);
        menu.Items.Add("停止当前手机推理",null,async (_,_)=>{
            var target=agent.Active;
            if(target!="")await agent.Stop(target);
        });
        menu.Items.Add("清空手机对话上下文缓存",null,(_,_)=>agent.Contexts.Clear());
        expiry.Tick+=(_,_)=>{agent.Expire();agent.Contexts.Prune();};
        expiry.Start();
        menu.Items.Add("检查 Strata 连接",null,async (_,_)=>{
            model.Text="正在查询本机模型…";
            try{
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(6));
                using var check=CreateApi(_=>{});
                var names=await check.Models(timeout.Token);
                model.Text="可用 · "+names[0];
            }catch(InvalidOperationException e)when(e.Message=="AUTH_FAILED"){
                model.Text="鉴权失败，请设置 API 密钥";
            }catch{model.Text="模型不可用，请检查端口和 Strata";}
            if(icon.Visible)icon.ShowBalloonTip(4000,"Strata",model.Text,ToolTipIcon.Info);
        });
        menu.Items.Add("自动识别 Strata 端口…",null,(_,_)=>{
            using var dialog=new OpenFileDialog{Title="选择 Strata 安装目录下的 node\\node.exe",Filter="Strata 主机|node.exe"};
            if(dialog.ShowDialog()!=DialogResult.OK)return;
            try{
                var detected=HostPort.Resolve(dialog.FileName);
                settings.SetValue("HostExecutable",dialog.FileName);
                model.Text=$"已识别本机端口 {detected}，请刷新模型";
                active?.Cancel();
            }catch(HttpRequestException){MessageBox.Show("没有找到唯一的回环监听端口，请先启动 Strata。");}
        });
        menu.Items.Add("设置回环端口",null,(_,_)=>{
            if(ushort.TryParse(Interaction.InputBox("127.0.0.1 端口","Strata",Port.ToString()),out var p)&&p>0){
                settings.DeleteValue("HostExecutable",false);settings.SetValue("Port",(int)p);active?.Cancel();
            }
        });
        menu.Items.Add("设置 API 密钥",null,(_,_)=>{
            using var dialog=new Form{Text="Strata 密钥（留空清除）",Width=400,Height=130};
            var box=new TextBox{Dock=DockStyle.Top,UseSystemPasswordChar=true};
            var ok=new Button{Text="保存",Dock=DockStyle.Bottom,DialogResult=DialogResult.OK};
            dialog.Controls.AddRange([box,ok]);
            if(dialog.ShowDialog()!=DialogResult.OK)return;
            try{
                var vault=new PasswordVault();
                if(!string.IsNullOrWhiteSpace(box.Text))vault.Add(new(Vault,"local",box.Text.Trim()));
                else if(Key()!="")vault.Remove(vault.Retrieve(Vault,"local"));
            }catch{MessageBox.Show("无法更新 Windows 凭据，请检查凭据管理器。");return;}
            active?.Cancel();
        });
        menu.Items.Add("立即断开",null,(_,_)=>active?.Cancel());
        menu.Items.Add("解除绑定",null,(_,_)=>{
            foreach(var key in shareKeys.Append("PhoneWorkspace").Distinct()){
                settings.DeleteValue(key,false);settings.DeleteValue(key+"Path",false);
            }
            foreach(var item in fixedItems)item.Checked=false;
            roots.Clear();
            while(folders.DropDownItems.Count>fixedItems.Count+1)
                folders.DropDownItems.RemoveAt(folders.DropDownItems.Count-1);
            agent.Clear();settings.DeleteValue("Device",false);active?.Cancel();
        });
        menu.Items.Add("退出",null,(_,_)=>{DisableBluetooth();icon.Dispose();ExitThread();});
        ui.BeginInvoke(ConfigureBluetooth);
    }
    static void TraceStage(string code){
        try{
            var folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"StrataBluetooth");
            Directory.CreateDirectory(folder);
            var path=Path.Combine(folder,"connection.log");
            if(File.Exists(path)&&new FileInfo(path).Length>524288)File.Move(path,path+".old",true);
            File.AppendAllText(path,$"{DateTimeOffset.Now:O} {Environment.ProcessId} {code}\n");
        }catch(IOException){}catch(UnauthorizedAccessException){}
    }
    void DisableBluetooth(){
        var previous=endpoint;
        endpoint=null;
        active?.Cancel();
        previous?.Dispose();
        state.Text="蓝牙已关闭";
    }
    async void ConfigureBluetooth(){
        DisableBluetooth();
        if(!bluetooth.Checked)return;
        state.Text="正在注册蓝牙服务";
        var current=endpoint=new BluetoothEndpoint();
        try{
            await current.Start(socket=>{
                try{ui.BeginInvoke(()=>{
                    if(endpoint==current)Accept(socket);
                    else socket.Dispose();
                });}catch(InvalidOperationException){socket.Dispose();}
            });
            if(endpoint!=current)return;
            state.Text="等待已配对手机";
            TraceStage("listening");
        }catch(Exception ex){
            if(endpoint!=current)return;
            DisableBluetooth();
            TraceStage($"listen_failed {ex.HResult:X}");
            state.Text=$"蓝牙注册失败 {ex.HResult:X}，请重新开启";
            bluetooth.Checked=false;
            icon.ShowBalloonTip(5000,"Strata",state.Text,ToolTipIcon.Error);
        }
    }
    static bool ConfirmDevice(string name,string address,CancellationToken token){
        using var dialog=new Form{
            Text="首次绑定",TopMost=true,StartPosition=FormStartPosition.CenterScreen,
            FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false,
            ClientSize=new Size(470,200),AutoScaleMode=AutoScaleMode.Dpi
        };
        var prompt=new Label{Dock=DockStyle.Fill,Padding=new Padding(16),UseMnemonic=false,
            Text=$"允许以下设备访问聊天和授权目录吗？\n\n{name}\n蓝牙地址  {address}"};
        var accept=new Button{Text="允许绑定",DialogResult=DialogResult.Yes,AutoSize=true};
        var reject=new Button{Text="拒绝",DialogResult=DialogResult.No,AutoSize=true};
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=54,Padding=new Padding(8),FlowDirection=FlowDirection.RightToLeft};
        buttons.Controls.AddRange([reject,accept]);
        dialog.Controls.AddRange([prompt,buttons]);
        dialog.CancelButton=reject;
        dialog.Shown+=(_,_)=>{dialog.Activate();reject.Focus();};
        var deadline=Environment.TickCount64+38000;
        using var timer=new System.Windows.Forms.Timer{Interval=250};
        timer.Tick+=(_,_)=>{
            long remaining=deadline-Environment.TickCount64;
            if(remaining<=0||token.IsCancellationRequested){
                TraceStage("binding_timeout");
                dialog.DialogResult=DialogResult.Cancel;
            }else dialog.Text=$"首次绑定 · {(remaining+999)/1000} 秒后自动拒绝";
        };
        timer.Start();
        return dialog.ShowDialog()==DialogResult.Yes && !token.IsCancellationRequested && Environment.TickCount64<deadline;
    }
    async void Accept(StreamSocket socket){
        using var conn=socket;
        if(active!=null){TraceStage("busy");return;}
        TraceStage("incoming");
        using var stop=active=new();
        using var reg=stop.Token.Register(socket.Dispose);
        try{
            // This socket can only originate from our authenticated RFCOMM listener.
            // WinRT reports PlainSocket even on an authenticated, encrypted BR/EDR link.
            // Enforce encryption at bind time, then verify transport, pairing and identity.
            if(socket.Information.RemoteHostName.Type!=Windows.Networking.HostNameType.Bluetooth){
                TraceStage("wrong_transport");return;
            }
            TraceStage("rfcomm "+socket.Information.ProtectionLevel);
            using var device=await BluetoothDevice.FromHostNameAsync(socket.Information.RemoteHostName);
            stop.Token.ThrowIfCancellationRequested();
            if(device==null||device.BluetoothAddress==0||!device.DeviceInformation.Pairing.IsPaired){TraceStage("not_paired");return;}
            TraceStage("paired");
            peer=device.BluetoothAddress.ToString("X12");
            if(settings.GetValue("Device")==null && ConfirmDevice(device.Name,peer,stop.Token))
                settings.SetValue("Device",peer);
            if(peer!=settings.GetValue("Device") as string){TraceStage("binding_rejected");return;}
            TraceStage("bound");
            agent.Contexts.Bind(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "StrataBluetooth","Contexts"),peer,TraceStage);
            state.Text="已绑定，等待手机握手";
            var wire=new Wire(socket.InputStream.AsStreamForRead(),socket.OutputStream.AsStreamForWrite());
            using var api=CreateApi(name=>ui.BeginInvoke(()=>model.Text=name));
            var session=new Session(wire,api,new Files(new(shares)),stage=>{
                TraceStage(stage);
                if(stage=="request_all_drives"){
                    ui.BeginInvoke(()=>{
                        if(active==stop && !stop.IsCancellationRequested && !allDrives.Checked)allDrives.PerformClick();
                    });
                    return;
                }
                if(stage is not ("hello_sent" or "ready"))return;
                ui.BeginInvoke(()=>{
                    if(active==stop && !stop.IsCancellationRequested)state.Text=stage=="ready"?"已连接 "+peer:"握手已回复，等待手机确认";
                });
            },agent);
            await Task.Run(()=>session.Run(stop.Token));
        }catch(Exception e){TraceStage(stop.IsCancellationRequested?"local_close":$"closed {e.GetType().Name} {e.HResult:X}");}
        finally{stop.Cancel();active=null;peer=null;if(endpoint!=null)state.Text="等待已配对手机";model.Text="模型未查询";}
    }
    [STAThread] static void Main(){
        using var singleton=new Mutex(true,@"Local\StrataBluetooth-bcca0ff8",out var first);
        if(!first){MessageBox.Show("桥接程序已在运行，请查看系统托盘。","Strata 蓝牙");return;}
        ApplicationConfiguration.Initialize();Application.Run(new Tray());
    }
}
