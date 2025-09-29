dotnet clean
dotnet test
dotnet run --project RaptorQ.Runner -c Release
dotnet run --project RaptorQ.TestVectorVerifier -c Release
dotnet run --project RaptorQ.Example -c Release
