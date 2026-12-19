# SqlTools.Hosting

## Description
This library contains the necessary classes for implementing an Azure Data Studio [language server](https://code.visualstudio.com/api/language-extensions/language-server-extension-guide). It provides a simple and easy-to-use API for handling JSON-RPC requests and responses, and supports adding LSP messages and notifications. 

## Usage
Example of using a service host to implement a JSON rpc server and registering a service with it.

```cs
using System;
using System.Diagnostics;
using System.IO;
using Microsoft.SqlTools.Utility;
using Microsoft.SqlTools.Extensibility;
using Microsoft.SqlTools.Hosting;

namespace Microsoft.SqlTools.SampleService
{
    internal class Program
    {
        private const string ServiceName = "MicrosoftSqlToolsSampleService.exe";

        internal static void Main(string[] args)
        {
            try
            {
                // reading command-line arguments
                CommandOptions commandOptions = new CommandOptions(args, ServiceName);


                // Using the command-line arguments to initialize the logger included in the library
                string logFilePath = "MicrosoftSqlToolsSampleService";
                if (!string.IsNullOrWhiteSpace(commandOptions.LogFilePath))
                {
                    logFilePath = Path.Combine(commandOptions.LogFilePath, logFilePath);
                } else 
                {
                    logFilePath = Logger.GenerateLogFilePath(logFilePath);
                    
                }

                Logger.Initialize(
                    tracingLevel: SourceLevels.Verbose, 
                    logFilePath: logFilePath, "MicrosoftSqlToolsSampleService", 
                    commandOptions.AutoFlushLog
                );

                Logger.Verbose("Starting SqlTools Sample Services.....");

                // Creating the service host
                ServiceHostBase serviceHost = new SampleServiceHost(new StdioServerChannel());

                // Creating the services and registering them, so they can look each other up
                IHostedService[] services = [new SampleService()];
                RegisteredServiceProvider serviceProvider = new RegisteredServiceProvider();
                serviceProvider.Register<IHostedService>(() => services);

                // Letting each service register its request handlers
                foreach (IHostedService service in serviceProvider.GetServices<IHostedService>())
                {
                    serviceProvider.RegisterSingleService(service.ServiceType, service);
                    service.InitializeService(serviceHost);
                }

                serviceHost.Start().Wait();
                serviceHost.WaitForExitAsync().Wait();

                Logger.Verbose("SqlTools Sample Services stopped.");

            }
            catch (Exception e)
            {
                Logger.Error(string.Format("An unhandled exception occurred: {0}", e));
                Environment.Exit(1);
            }
        }
    }
}

```

### Implementing a service.
```cs
namespace Microsoft.SqlTools.SampleServer.Service
{
    public class SampleService : HostedService<SampleService>
    {
        public override void InitializeService(IProtocolEndpoint serviceHost)
        {
            serviceHost.SetRequestHandler(MyRequest.Type, HandleMyRequest);
        }
    }
}
```

## Compatibility

The library has been tested with and is compatible with following other JSON-RPC library:

* [sqlops-dataprotocolclient](https://github.com/microsoft/sqlops-dataprotocolclient)


