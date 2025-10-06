# Semantic Search Sample

## Setup Instructions

This application requires Azure OpenAI credentials to function properly.

### Environment Variables

Set the following environment variables:

- `AZURE_OPENAI_ENDPOINT`: Your Azure OpenAI endpoint URL
- `AZURE_OPENAI_API_KEY`: Your Azure OpenAI API key  
- `AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT`: Your embeddings deployment name

### Alternative: App.config

You can also set these values in the `App.config` file, but **do not commit real API keys to version control**.

### Database

The application will automatically create a SQL Server database named `SemanticSearchSampleDb` if it doesn't exist, using the connection string in `App.config`.

## Security Note

Never commit API keys or sensitive configuration to version control. Use environment variables or local configuration files that are excluded from Git.