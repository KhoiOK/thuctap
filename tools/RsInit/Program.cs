using MongoDB.Bson;
using MongoDB.Driver;

// Initiates the single-node replica set "rs0" used by the local development
// and the test environment. A replica set is required for the multi-document
// transactions of the application.
var connectionString = args.Length > 0 ? args[0] : "mongodb://127.0.0.1:27017";

// A node that belongs to a replica set that was not initiated yet cannot be reached
// through the normal server selection (the driver waits for a PRIMARY that does not
// exist). Two settings are needed to talk to such a node:
//
// - "directConnection": bypasses the topology discovery and talks to the node directly.
// - ReadPreference.Nearest: the default read preference is "Primary". A node whose
//   replica set was never initiated reports the type "ReplicaSetGhost" and has no
//   PRIMARY, so a Primary read preference makes the driver time out during server
//   selection and "replSetInitiate" is never sent.
var settings = MongoClientSettings.FromConnectionString(connectionString);
settings.DirectConnection = true;
settings.ReadPreference = ReadPreference.Nearest;
settings.ServerSelectionTimeout = TimeSpan.FromSeconds(15);
settings.ConnectTimeout = TimeSpan.FromSeconds(15);

var client = new MongoClient(settings);
var admin = client.GetDatabase("admin");

// If the replica set is already configured there is nothing to do.
try
{
    var status = await admin.RunCommandAsync<BsonDocument>(new BsonDocument("replSetGetStatus", 1));
    if (status.TryGetValue("myState", out var myState) && myState.ToInt32() == 1)
    {
        Console.WriteLine("Replica set 'rs0' is already initialized and PRIMARY.");
        return 0;
    }
}
catch (MongoCommandException ex) when (ex.CodeName == "NoReplicationEnabled" || ex.CodeName == "NotYetInitialized")
{
    // Expected: the node has no replica set configuration yet. Fall through and initiate it.
}
catch (MongoCommandException ex) when (ex.Code == 94)
{
    // NotYetInitialized
}

try
{
    var config = new BsonDocument
    {
        { "_id", "rs0" },
        { "members", new BsonArray { new BsonDocument { { "_id", 0 }, { "host", "127.0.0.1:27017" } } } }
    };

    await admin.RunCommandAsync<BsonDocument>(new BsonDocument
    {
        { "replSetInitiate", config }
    });

    Console.WriteLine("Replica set 'rs0' initiated.");
}
catch (MongoCommandException ex) when (ex.CodeName == "AlreadyInitialized")
{
    Console.WriteLine("Replica set 'rs0' was already initialized.");
}

// Wait until the node becomes PRIMARY.
for (var i = 0; i < 60; i++)
{
    var status = await admin.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1));
    if (status.TryGetValue("isWritablePrimary", out var isPrimary) && isPrimary.ToBoolean())
    {
        Console.WriteLine("The node is PRIMARY. Transactions are available.");
        return 0;
    }

    await Task.Delay(1000);
}

Console.Error.WriteLine("The node did not become PRIMARY in time.");
return 1;
