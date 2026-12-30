using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Graph.Core;

namespace Graph.Geometry.Worker;

/// <summary>One isolated, disposable OCCT child process per kernel instance. Requests are serialized;
/// a killed/cancelled/failed process is never reused. No client file path travels over the wire.</summary>
public sealed class GeometryWorkerKernel : IGeometryKernel
{
    private readonly string _workerDll;
    private readonly string? _nativeLibraryPath;
    private readonly string _dotnetHost;
    private readonly bool _useStdio;
    private readonly SemaphoreSlim _requests=new(1,1);
    private readonly object _lifecycle=new();
    private Process? _process;
    private Stream? _fromWorker,_toWorker;
    private NamedPipeServerStream? _pipe;
    private string? _scratch;
    private volatile bool _disposed;
    private volatile bool _restartRequired;
    private long _requestId;
    public string KernelId=>"occt";
    public string KernelVersion {get;private set;}="uninitialized";
    public int? WorkerProcessId { get {lock(_lifecycle){return _process is {HasExited:false} p?p.Id:null;}} }

    public GeometryWorkerKernel(string workerDll,string? nativeLibraryPath=null,string? dotnetHost=null,bool? useStdio=null)
    {
        _workerDll=Path.GetFullPath(workerDll);
        if(!File.Exists(_workerDll))throw new GeometryKernelException("kernel_unavailable","Geometry worker assembly is missing.");
        _nativeLibraryPath=nativeLibraryPath is null?null:Path.GetFullPath(nativeLibraryPath);
        _dotnetHost=dotnetHost??Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")??"dotnet";
        _useStdio=useStdio??!OperatingSystem.IsWindows();
        if(_useStdio&&OperatingSystem.IsWindows())
            throw new GeometryKernelException("invalid_worker_configuration","Windows uses isolated NamedPipe transport.");
    }

    public Task<GeometryResult> EvaluateAsync(GeometryRecipe recipe,GeometryQuery query,GeometrySettings settings,
        CancellationToken cancellationToken=default)
    {
        settings.Validate();recipe.CheckBudget(settings.MaxOperations);
        return Execute(recipe,null,null,query,settings,(stream,id,ct)=>Wire.ReadResult(stream,id,settings,query,ct),cancellationToken);
    }
    public Task<GeometryResult> ImportAsync(GeometryArtifact artifact,GeometryQuery query,GeometrySettings settings,
        CancellationToken cancellationToken=default)
    {
        settings.Validate();
        if(artifact.Format is not (GeometryExchangeFormat.Step or GeometryExchangeFormat.Brep or GeometryExchangeFormat.Iges))
            throw new GeometryKernelException("unsupported_format","Worker import requires STEP, BREP or IGES.");
        return Execute(null,artifact,null,query,settings,(stream,id,ct)=>Wire.ReadResult(stream,id,settings,query,ct),cancellationToken);
    }

    public Task<GeometryComparisonResult> CompareAsync(GeometryRecipe left,GeometryRecipe right,GeometrySettings settings,
        CancellationToken cancellationToken=default)
    {
        settings.Validate();GeometryRecipe.Boolean(GeometryOperation.Intersect,left,right).CheckBudget(settings.MaxOperations);
        return Execute(left,null,right,new GeometryQuery(),settings,(stream,id,ct)=>Wire.ReadComparison(stream,id,settings,ct),cancellationToken);
    }

    private async Task<T> Execute<T>(GeometryRecipe? recipe,GeometryArtifact? artifact,GeometryRecipe? compare,GeometryQuery query,
        GeometrySettings settings,Func<Stream,long,CancellationToken,Task<T>> read,CancellationToken caller)
    {
        if(_disposed)throw new ObjectDisposedException(nameof(GeometryWorkerKernel));
        await _requests.WaitAsync(caller);
        using var timeout=new CancellationTokenSource(settings.TimeoutMilliseconds);
        using var memory=new CancellationTokenSource();
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(caller,timeout.Token,memory.Token);
        using var done=new CancellationTokenSource();
        using var kill=linked.Token.Register(TerminateWorker);
        Task watch=Task.CompletedTask;
        try
        {
            if(_disposed)throw new ObjectDisposedException(nameof(GeometryWorkerKernel));
            linked.Token.ThrowIfCancellationRequested();
            watch=WatchMemory(settings.MaxNativeMemoryMb,memory,done.Token);
            await EnsureProcess(linked.Token);
            var id=Interlocked.Increment(ref _requestId);
            var request=new Request(id,recipe,query,settings,artifact?.Format,artifact?.Fidelity,artifact?.Bytes.Count??0,compare);
            await Wire.WriteControl(_toWorker!,request,linked.Token);
            if(artifact is not null){await _toWorker!.WriteAsync(artifact.Bytes.ToArray(),linked.Token);await _toWorker.FlushAsync(linked.Token);}
            var result=await read(_fromWorker!,id,linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            // A fast operation still undergoes the RSS cap check even if between watchdog ticks.
            if(OverMemory(settings.MaxNativeMemoryMb))throw new GeometryKernelException("geometry_budget_exceeded","Geometry worker exceeded its process memory budget.");
            return result;
        }
        catch(Exception) when(caller.IsCancellationRequested)
        {Reset();throw new OperationCanceledException(caller);}
        catch(Exception) when(timeout.IsCancellationRequested)
        {Reset();throw new GeometryKernelException("geometry_timeout","Geometry worker was terminated after the operation timeout.");}
        catch(Exception) when(memory.IsCancellationRequested)
        {Reset();throw new GeometryKernelException("geometry_budget_exceeded","Geometry worker exceeded its process memory budget.");}
        catch(GeometryKernelException)
        {Reset();throw;}
        catch(Exception e) when(e is IOException or InvalidOperationException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        {Reset();throw new GeometryKernelException("geometry_worker_failed","Geometry worker exited or returned an invalid frame; the next operation starts a fresh process.");}
        finally
        {
            done.Cancel();
            await watch;
            _requests.Release();
        }
    }

    private async Task EnsureProcess(CancellationToken ct)
    {
        lock(_lifecycle)
        {
            if(!_restartRequired&&_process is {HasExited:false} && _fromWorker is not null&&_toWorker is not null)return;
        }
        Reset();
        string pipeName="nvp-geometry-"+Guid.NewGuid().ToString("N");
        var psi=new ProcessStartInfo(_dotnetHost){UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardError=true,RedirectStandardInput=_useStdio,RedirectStandardOutput=_useStdio};
        psi.ArgumentList.Add(_workerDll);
        psi.ArgumentList.Add(_useStdio?"--stdio":"--pipe");
        if(!_useStdio)psi.ArgumentList.Add(pipeName);
        if(_nativeLibraryPath is not null){psi.ArgumentList.Add("--native");psi.ArgumentList.Add(_nativeLibraryPath);}
        lock(_lifecycle)
        {
            ct.ThrowIfCancellationRequested();
            if(_disposed)throw new ObjectDisposedException(nameof(GeometryWorkerKernel));
            if(!_useStdio)_pipe=new NamedPipeServerStream(pipeName,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            _scratch=CreateScratch();
            psi.Environment["TMPDIR"]=_scratch;psi.Environment["TEMP"]=_scratch;psi.Environment["TMP"]=_scratch;
            _process=Process.Start(psi)??throw new GeometryKernelException("geometry_worker_failed","Geometry worker could not start.");
            _restartRequired=false;
            _process.ErrorDataReceived+=(_,__)=>{};_process.BeginErrorReadLine();
            if(_useStdio){_fromWorker=_process.StandardOutput.BaseStream;_toWorker=_process.StandardInput.BaseStream;}
            else {_fromWorker=_pipe;_toWorker=_pipe;}
        }
        if(!_useStdio)await _pipe!.WaitForConnectionAsync(ct);
        var hello=await Wire.ReadControl<Hello>(_fromWorker!,ct);
        if(hello.ErrorCode is not null)throw new GeometryKernelException(hello.ErrorCode,hello.ErrorMessage??"Geometry worker could not initialize.");
        if(hello.Protocol!=1||string.IsNullOrWhiteSpace(hello.KernelVersion))
            throw new GeometryKernelException("invalid_worker_frame","Geometry worker protocol version mismatch.");
        KernelVersion=hello.KernelVersion;
    }

    private bool OverMemory(int maxMemoryMb)
    {
        lock(_lifecycle)
        {
            try {if(_process is not {HasExited:false} p)return false;p.Refresh();return p.WorkingSet64>maxMemoryMb*1024L*1024L;}
            catch(InvalidOperationException){return false;}
            catch(System.ComponentModel.Win32Exception){return false;}
        }
    }

    private async Task WatchMemory(int cap,CancellationTokenSource exceeded,CancellationToken done)
    {
        try
        {
            while(!done.IsCancellationRequested)
            {
                if(OverMemory(cap)){exceeded.Cancel();return;}
                await Task.Delay(100,done);
            }
        }
        catch(OperationCanceledException) when(done.IsCancellationRequested){}
    }

    /// <summary>Explicit kill/cancel path also used by the watchdog. A later request starts a new child.</summary>
    public void TerminateWorker()
    {
        lock(_lifecycle)
        {
            _restartRequired=true;
            try {if(_process is {HasExited:false} p)p.Kill(entireProcessTree:true);}
            catch(InvalidOperationException){}
            catch(System.ComponentModel.Win32Exception){}
            // If a child dies before opening a NamedPipe, unblock the waiting server as well.
            try{_pipe?.Dispose();}catch(IOException){}
        }
    }

    private void Reset()
    {
        lock(_lifecycle)
        {
            TerminateWorker();
            try{_fromWorker?.Dispose();}catch(IOException){}
            if(!ReferenceEquals(_fromWorker,_toWorker))try{_toWorker?.Dispose();}catch(IOException){}
            _fromWorker=null;_toWorker=null;_pipe=null;
            try{_process?.WaitForExit(1000);}catch(InvalidOperationException){}
            _process?.Dispose();_process=null;KernelVersion="uninitialized";
            if(_scratch is not null)
            {try{Directory.Delete(_scratch,true);}catch(IOException){}catch(UnauthorizedAccessException){}
                _scratch=null;}
        }
    }
    [DllImport("libc",SetLastError=true)] private static extern int mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path,uint mode);
    private static string CreateScratch()
    {
        var path=Path.Combine(Path.GetTempPath(),"nvp-worker-"+Guid.NewGuid().ToString("N"));
        if(OperatingSystem.IsWindows())Directory.CreateDirectory(path);
        else if(mkdir(path,0x1c0)!=0)throw new GeometryKernelException("geometry_io_error","Could not create private worker directory.");
        return path;
    }
    public void Dispose(){_disposed=true;Reset();}
}
