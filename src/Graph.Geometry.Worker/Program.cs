using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Graph.Core;
using Graph.Geometry.Occt;
using Microsoft.Win32.SafeHandles;

namespace Graph.Geometry.Worker;

internal static class Program
{
    // Native STEP/C++ code may log on stdout. In stdio mode preserve a duplicate of the
    // original descriptor for the framed protocol, and redirect native stdout to stderr.
    [DllImport("libc",SetLastError=true)] private static extern int dup(int fd);
    [DllImport("libc",SetLastError=true)] private static extern int dup2(int oldfd,int newfd);
    private static (Stream Input,Stream Output) OpenStdio()
    {
        if(OperatingSystem.IsWindows())throw new InvalidOperationException("Windows worker requires a named pipe.");
        int fd=dup(1);
        if(fd<0)throw new IOException("Could not duplicate protocol descriptor.");
        var output=new FileStream(new SafeFileHandle(new IntPtr(fd),ownsHandle:true),FileAccess.Write);
        if(dup2(2,1)<0){output.Dispose();throw new IOException("Could not redirect native stdout.");}
        return(Console.OpenStandardInput(),output);
    }

    public static async Task<int> Main(string[] args)
    {
        if(!BitConverter.IsLittleEndian)return 2;
        if(args.Length<1)return 2;
        Stream input,output;int offset;
        if(args[0]=="--stdio"){(input,output)=OpenStdio();offset=1;}
        else if(args[0]=="--pipe"&&args.Length>=2)
        {
            var pipe=new NamedPipeClientStream(".",args[1],PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(15000);input=output=pipe;offset=2;
        }
        else return 2;
        string? path=null;
        if(args.Length==offset+2&&args[offset]=="--native")path=args[offset+1];
        else if(args.Length!=offset)return 2;
        using(input)
        using(output)
        {
            OcctGeometryKernel kernel;
            try{kernel=new OcctGeometryKernel(path);}
            catch(GeometryKernelException e)
            {await Wire.WriteControl(output,new Hello(1,ErrorCode:e.Code,ErrorMessage:e.Message),CancellationToken.None);return 1;}
            using(kernel)
            {
                await Wire.WriteControl(output,new Hello(1,kernel.KernelVersion),CancellationToken.None);
                while(true)
                {
                    Request request;
                    try{request=await Wire.ReadControl<Request>(input,CancellationToken.None);}
                    catch(EndOfStreamException){return 0;}
                    catch{return 2;}
                    try
                    {
                        request.Settings.Validate();
                        if(request.CompareRecipe is not null)
                        {
                            if(request.Recipe is null||request.ImportFormat is not null||request.ImportBytes!=0||
                                request.ImportFidelity is not null||request.Query.IncludeMesh||request.Query.ExportFormat is not null)
                                throw new GeometryKernelException("invalid_worker_frame","Invalid comparison request.");
                            var comparison=await kernel.CompareAsync(request.Recipe,request.CompareRecipe,request.Settings);
                            await Wire.WriteControl(output,new Response(request.Id,Comparison:comparison),CancellationToken.None);
                            continue;
                        }
                        GeometryResult result;
                        if(request.ImportFormat is { } format)
                        {
                            if(request.Recipe is not null||request.ImportFidelity is null||request.ImportBytes<=0)
                                throw new GeometryKernelException("invalid_worker_frame","Invalid import request.");
                            var bytes=await Wire.ReadBytes(input,request.ImportBytes,Wire.MaxArtifactBytes,CancellationToken.None);
                            result=await kernel.ImportAsync(new GeometryArtifact(format,request.ImportFidelity.Value,bytes),
                                request.Query,request.Settings);
                        }
                        else
                        {
                            if(request.Recipe is null||request.ImportBytes!=0||request.ImportFidelity is not null)
                                throw new GeometryKernelException("invalid_worker_frame","Invalid geometry request.");
                            result=await kernel.EvaluateAsync(request.Recipe,request.Query,request.Settings);
                        }
                        await Wire.WriteResult(output,request.Id,result,CancellationToken.None);
                    }
                    catch(GeometryKernelException e)
                    {
                        // On a protocol/application failure terminate, rather than trusting a possibly
                        // partially consumed request or native session in another request.
                        await Wire.WriteControl(output,new Response(request.Id,e.Code,e.Message),CancellationToken.None);
                        return 1;
                    }
                    catch
                    {
                        await Wire.WriteControl(output,new Response(request.Id,"geometry_worker_failed","Geometry worker rejected the operation."),CancellationToken.None);
                        return 1;
                    }
                }
            }
        }
    }
}
