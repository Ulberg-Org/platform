/// The environment's Postgres (D85): a server per app database, never shared with another app, as locally (one
/// container per database). Each is private and Entra only; their Entra admin is one managed identity per
/// environment, which the roles Jobs use. The settings the platform owns (D93), and each app's database with its
/// service's identity.
module Platform.Environment.Postgres

open Pulumi
open Pulumi.FSharp
open Pulumi.AzureNative
open Platform.Environment.Desired

/// The servers' version, size and the tier the size belongs to.
type Settings =
    {
        version: string
        sku: string
        tier: PostgresTier
    }

let private skuTier =
    function
    | Burstable -> DBforPostgreSQL.SkuTier.Burstable
    | GeneralPurpose -> DBforPostgreSQL.SkuTier.GeneralPurpose
    | MemoryOptimized -> DBforPostgreSQL.SkuTier.MemoryOptimized

/// An app database on its own server, and the identity its service signs in as.
type AppServer =
    {
        app: AppDatabase
        server: DBforPostgreSQL.Server
        administrator: DBforPostgreSQL.Administrator
        restart: Pulumi.Command.Local.Command
        identity: ManagedIdentity.UserAssignedIdentity
        database: DBforPostgreSQL.Database
    }

type Deployed =
    {
        admin: ManagedIdentity.UserAssignedIdentity
        adminFederation: ManagedIdentity.FederatedIdentityCredential
        servers: AppServer list
    }

/// `issuer`: the cluster's OIDC issuer, which the pods' identities trust (workload identity, D69);
/// `adminAccount`: the Kubernetes service account the roles Jobs run as.
let deploy
    (stack: Stack)
    (vnet: VirtualNetwork.Deployed)
    (settings: Settings)
    (databases: AppDatabase list)
    (issuer: Output<string>)
    (adminAccount: string)
    : Deployed =
    let environment = stack.environment
    let names = stack.names
    let groupName = input names.group

    let admin =
        ManagedIdentity.UserAssignedIdentity(
            names.databaseAdmin,
            ManagedIdentity.UserAssignedIdentityArgs(ResourceGroupName = groupName, ResourceName = names.databaseAdmin)
        )

    // Identities that pods use (workload identity, D69): trusted for one Kubernetes service account each.
    let federate (identity: ManagedIdentity.UserAssignedIdentity) (identityName: string) (subject: string) =
        ManagedIdentity.FederatedIdentityCredential(
            $"{identityName}-aks",
            ManagedIdentity.FederatedIdentityCredentialArgs(
                ResourceGroupName = groupName,
                ResourceName = identity.Name,
                FederatedIdentityCredentialResourceName = "aks",
                Issuer = io issuer,
                Subject = subject,
                Audiences = inputList [ input "api://AzureADTokenExchange" ]
            )
        )

    let appServer (d: AppDatabase) =
        let serverName = AppDatabase.server names environment d

        let server =
            DBforPostgreSQL.Server(
                serverName,
                DBforPostgreSQL.ServerArgs(
                    ResourceGroupName = groupName,
                    ServerName = serverName,
                    Version = settings.version,
                    Sku = DBforPostgreSQL.Inputs.SkuArgs(Name = settings.sku, Tier = skuTier settings.tier),
                    Storage = DBforPostgreSQL.Inputs.StorageArgs(StorageSizeGB = 32),
                    Network =
                        DBforPostgreSQL.Inputs.NetworkArgs(
                            DelegatedSubnetResourceId = vnet.databaseSubnet.Id,
                            PrivateDnsZoneArmResourceId = vnet.zone.Id,
                            PublicNetworkAccess = DBforPostgreSQL.ServerPublicNetworkAccessState.Disabled
                        ),
                    AuthConfig =
                        DBforPostgreSQL.Inputs.AuthConfigArgs(
                            ActiveDirectoryAuth = DBforPostgreSQL.MicrosoftEntraAuth.Enabled,
                            PasswordAuth = DBforPostgreSQL.PasswordBasedAuth.Disabled,
                            TenantId = stack.tenantId
                        ),
                    HighAvailability =
                        DBforPostgreSQL.Inputs.HighAvailabilityArgs(
                            Mode = DBforPostgreSQL.PostgreSqlFlexibleServerHighAvailabilityMode.Disabled
                        ),
                    Backup =
                        DBforPostgreSQL.Inputs.BackupArgs(
                            BackupRetentionDays = 7,
                            GeoRedundantBackup = DBforPostgreSQL.GeographicallyRedundantBackup.Disabled
                        )
                ),
                CustomResourceOptions(DependsOn = inputList [ input (vnet.zoneLink :> Resource) ])
            )

        let administrator =
            DBforPostgreSQL.Administrator(
                $"{serverName}-admin",
                DBforPostgreSQL.AdministratorArgs(
                    ResourceGroupName = groupName,
                    ServerName = server.Name,
                    ObjectId = admin.PrincipalId,
                    PrincipalName = admin.Name,
                    PrincipalType = DBforPostgreSQL.PrincipalType.ServicePrincipal,
                    TenantId = stack.tenantId
                ),
                // Goes with the server: dropped on its own, Postgres refuses (it granted the roles' memberships).
                CustomResourceOptions(DeletedWith = server)
            )

        // The settings the platform owns (D93), one after another (ServerSettings), then a restart: Postgres reads
        // shared_preload_libraries only at start, and Pulumi can't restart a server, so az does, as CI's apply
        // identity, once per server and preload. Azure runs one operation on a server at a time and refuses the
        // rest, so everything done to it is one chain: its admin, the settings, the restart, the app's database.
        let settingsApplied =
            ServerSettings.all
            |> List.fold
                (fun (previous: Resource list) (name, value) ->
                    [
                        DBforPostgreSQL.Configuration(
                            $"{serverName}-{name}",
                            DBforPostgreSQL.ConfigurationArgs(
                                ResourceGroupName = groupName,
                                ServerName = server.Name,
                                ConfigurationName = name,
                                Value = value,
                                Source = "user-override"
                            ),
                            CustomResourceOptions(
                                DeletedWith = server,
                                DependsOn = inputList (List.map input previous)
                            )
                        )
                        :> Resource
                    ])
                [ administrator :> Resource ]

        let restart =
            Pulumi.Command.Local.Command(
                $"{serverName}-restart",
                Pulumi.Command.Local.CommandArgs(
                    Create = "az postgres flexible-server restart --resource-group \"$GROUP\" --name \"$SERVER\"",
                    Environment = inputMap [ "GROUP", input names.group; "SERVER", input serverName ],
                    Triggers = inputList [ io (server.Id.Apply box); input (box ServerSettings.preload) ]
                ),
                CustomResourceOptions(DeletedWith = server, DependsOn = inputList (List.map input settingsApplied))
            )

        // The service's identity, which the database knows by name (D69, D85).
        let identityName = AppDatabase.identity environment d

        let identity =
            ManagedIdentity.UserAssignedIdentity(
                identityName,
                ManagedIdentity.UserAssignedIdentityArgs(ResourceGroupName = groupName, ResourceName = identityName)
            )

        federate identity identityName (AppDatabase.serviceAccount d) |> ignore

        {
            app = d
            server = server
            administrator = administrator
            restart = restart
            identity = identity
            database =
                DBforPostgreSQL.Database(
                    $"{serverName}-{d.name}",
                    DBforPostgreSQL.DatabaseArgs(
                        ResourceGroupName = groupName,
                        ServerName = server.Name,
                        DatabaseName = d.name,
                        Charset = "UTF8",
                        Collation = "en_US.utf8"
                    ),
                    CustomResourceOptions(DeletedWith = server, DependsOn = inputList [ input (restart :> Resource) ])
                )
        }

    {
        admin = admin
        adminFederation = federate admin names.databaseAdmin adminAccount
        servers = databases |> List.map appServer
    }
