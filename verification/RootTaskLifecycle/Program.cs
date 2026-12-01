// Host-only runtime lifecycle coverage. Not guest-language suspension proof.
if (args is ["--single-threaded"])
{
    RootTaskI64Tests.VerifyCallerDriven();
    Console.WriteLine("ROOT_TASK_CALLER_HOST_PASS");
    return;
}
await RootTaskI64Tests.Run().WaitAsync(TimeSpan.FromSeconds(120));
Console.WriteLine("ROOT_TASK_LIFECYCLE_HOST_PASS");
