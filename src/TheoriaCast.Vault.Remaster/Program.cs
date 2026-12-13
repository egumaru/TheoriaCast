using TheoriaCast.Music.Api;

using var cancel=new CancellationTokenSource();
Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;cancel.Cancel();};
try
{
    await CreatorAudio.RemasterCommand(args,cancel.Token);
    return 0;
}
catch (OperationCanceledException) { return 130; }
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
