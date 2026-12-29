import { verifyCosmosIndex } from "./verify-cosmos-index.mjs";

await verifyCosmosIndex({
  resourceGroup: process.env.AZURE_COSMOS_RESOURCE_GROUP, account: process.env.AZURE_COSMOS_ACCOUNT,
  database: process.env.AZURE_COSMOS_DATABASE || "travel", container: process.env.AZURE_COSMOS_CONTAINER
});
