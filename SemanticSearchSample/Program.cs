using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Configuration;

namespace SemanticSearchSample
{
    internal class Program
    {
        static void Main(string[] args)
        {
            RunAsync().GetAwaiter().GetResult();
        }

        private static async Task RunAsync()
        {
            var connectionString = ConfigurationManager.ConnectionStrings["DefaultConnection"]?.ConnectionString;

            await EnsureDatabaseExistsAsync(connectionString);
            await EnsureDatabaseObjectsAsync(connectionString);
            await SeedSampleDocumentsAsync(connectionString);
            await BackfillEmbeddingsAsync(connectionString);

            Console.Write("Enter a semantic query: ");
            var query = Console.ReadLine();
            if (string.IsNullOrWhiteSpace(query)) query = "sample";

            var top = await SemanticSearchAsync(connectionString, query, 5);
            Console.WriteLine();
            Console.WriteLine("Top results:");
            foreach (var r in top)
            {
                Console.WriteLine($"#{r.Id} | {r.Title} | score={r.Score:F4}");
            }
        }

        private static async Task EnsureDatabaseObjectsAsync(string connectionString)
        {
            using (var conn = new SqlConnection(connectionString))
            {
                await conn.OpenAsync();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"
IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'Documents')
BEGIN
    CREATE TABLE dbo.Documents (
        Id INT IDENTITY(1,1) PRIMARY KEY,
        Title NVARCHAR(200) NOT NULL,
        Body NVARCHAR(MAX) NULL,
        Embedding VARBINARY(MAX) NULL
    );
END
";
                await cmd.ExecuteNonQueryAsync();
            }
        }

        private static async Task EnsureDatabaseExistsAsync(string connectionString)
        {
            var csb = new SqlConnectionStringBuilder(connectionString);
            var databaseName = csb.InitialCatalog;
            if (string.IsNullOrWhiteSpace(databaseName)) return;

            var masterCsb = new SqlConnectionStringBuilder(connectionString)
            {
                InitialCatalog = "master"
            };

            try
            {
                using (var conn = new SqlConnection(masterCsb.ConnectionString))
                {
                    await conn.OpenAsync();
                    using (var check = conn.CreateCommand())
                    {
                        check.CommandText = "SELECT DB_ID(@name)";
                        check.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = databaseName });
                        var exists = await check.ExecuteScalarAsync();
                        if (exists == DBNull.Value || exists == null)
                        {
                            using (var create = conn.CreateCommand())
                            {
                                create.CommandText = "CREATE DATABASE [" + databaseName.Replace("]", "]]") + "]";
                                await create.ExecuteNonQueryAsync();
                            }
                        }
                    }
                }
            }
            catch (SqlException)
            {
                // If we cannot create the DB (permissions, etc.), continue and let later operations fail visibly.
            }
        }

        private static async Task SeedSampleDocumentsAsync(string connectionString)
        {
            using (var conn = new SqlConnection(connectionString))
            {
                await conn.OpenAsync();
                // Only seed if table is empty
                var countCmd = conn.CreateCommand();
                countCmd.CommandText = "SELECT COUNT(*) FROM dbo.Documents";
                var count = (int)await countCmd.ExecuteScalarAsync();
                if (count > 0) return;

                var docs = new List<(string Title, string Body)>
                {
                    ("Azure OpenAI intro", "Azure OpenAI provides REST APIs and SDKs for language and embeddings."),
                    ("LINQ to SQL", "LINQ to SQL is an ORM that maps SQL Server tables to .NET classes."),
                    ("Vector similarity", "Cosine similarity between embeddings helps measure semantic closeness."),
                    ("C# async", "Async and await simplify asynchronous programming in C#. "),
                    ("Databases", "Relational databases store tables, rows, and columns with strong consistency.")
                };

                foreach (var d in docs)
                {
                    var insert = conn.CreateCommand();
                    insert.CommandText = "INSERT INTO dbo.Documents(Title, Body) VALUES(@t, @b)";
                    insert.Parameters.Add(new SqlParameter("@t", SqlDbType.NVarChar, 200) { Value = d.Title });
                    insert.Parameters.Add(new SqlParameter("@b", SqlDbType.NVarChar) { Value = (object)d.Body ?? DBNull.Value });
                    await insert.ExecuteNonQueryAsync();
                }
            }
        }

        private static async Task BackfillEmbeddingsAsync(string connectionString)
        {
            var endpoint = GetSetting("AZURE_OPENAI_ENDPOINT");
            var apiKey = GetSetting("AZURE_OPENAI_API_KEY");
            var deployment = GetSetting("AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT");
            if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(deployment))
            {
                Console.WriteLine("Set AZURE_OPENAI_ENDPOINT, AZURE_OPENAI_API_KEY, AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT (env vars or App.config appSettings).");
                return;
            }

            using (var conn = new SqlConnection(connectionString))
            {
                await conn.OpenAsync();
                var select = conn.CreateCommand();
                select.CommandText = "SELECT TOP 50 Id, Title, Body FROM dbo.Documents WHERE Embedding IS NULL ORDER BY Id";
                using (var reader = await select.ExecuteReaderAsync())
                {
                    var items = new List<(int Id, string Title, string Body)>();
                    while (await reader.ReadAsync())
                    {
                        items.Add((reader.GetInt32(0), reader.GetString(1), reader.IsDBNull(2) ? string.Empty : reader.GetString(2)));
                    }
                    reader.Close();

                    foreach (var it in items)
                    {
                        var text = (it.Title ?? string.Empty) + "\n" + (it.Body ?? string.Empty);
                        var vec = await GetEmbeddingAsync(endpoint, apiKey, deployment, text);
                        var bytes = ToBytes(vec);

                        var update = conn.CreateCommand();
                        update.CommandText = "UPDATE dbo.Documents SET Embedding = @e WHERE Id = @id";
                        update.Parameters.Add(new SqlParameter("@e", SqlDbType.VarBinary) { Value = (object)bytes ?? DBNull.Value });
                        update.Parameters.Add(new SqlParameter("@id", SqlDbType.Int) { Value = it.Id });
                        await update.ExecuteNonQueryAsync();
                    }
                }
            }
        }

        private static async Task<List<(int Id, string Title, double Score)>> SemanticSearchAsync(string connectionString, string queryText, int take)
        {
            var endpoint = GetSetting("AZURE_OPENAI_ENDPOINT");
            var apiKey = GetSetting("AZURE_OPENAI_API_KEY");
            var deployment = GetSetting("AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT");
            var queryVec = await GetEmbeddingAsync(endpoint, apiKey, deployment, queryText ?? string.Empty);

            var results = new List<(int Id, string Title, double Score)>();
            using (var conn = new SqlConnection(connectionString))
            {
                await conn.OpenAsync();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT TOP 500 Id, Title, Embedding FROM dbo.Documents WHERE Embedding IS NOT NULL ORDER BY Id DESC";
                using (var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
                {
                    while (await reader.ReadAsync())
                    {
                        var id = reader.GetInt32(0);
                        var title = reader.GetString(1);
                        byte[] bytes;
                        long len = reader.GetBytes(2, 0, null, 0, 0);
                        bytes = new byte[len];
                        reader.GetBytes(2, 0, bytes, 0, (int)len);

                        var docVec = FromBytes(bytes);
                        var score = Cosine(queryVec, docVec);
                        results.Add((id, title, score));
                    }
                }
            }

            results.Sort((a, b) => b.Score.CompareTo(a.Score));
            if (results.Count > take) results = results.GetRange(0, take);
            return results;
        }

        private static string GetSetting(string key)
        {
            var v = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(v)) return v;
            return ConfigurationManager.AppSettings[key];
        }

        private static async Task<IReadOnlyList<float>> GetEmbeddingAsync(string endpoint, string apiKey, string deployment, string input)
        {
            using (var http = new HttpClient())
            {
                // API version may change; this version supports embeddings for Azure OpenAI
                var url = $"{endpoint.TrimEnd('/')}/openai/deployments/{deployment}/embeddings?api-version=2023-05-15";
                http.DefaultRequestHeaders.Clear();
                http.DefaultRequestHeaders.Add("api-key", apiKey);

                var payload = "{\"input\":\"" + JsonEscape(input ?? string.Empty) + "\"}";
                var content = new StringContent(payload, Encoding.UTF8, "application/json");
                var response = await http.PostAsync(url, content);
                response.EnsureSuccessStatusCode();
                var stream = await response.Content.ReadAsStreamAsync();
                var serializer = new DataContractJsonSerializer(typeof(EmbeddingsResponse));
                var parsed = (EmbeddingsResponse)serializer.ReadObject(stream);
                var emb = parsed != null && parsed.data != null && parsed.data.Count > 0 ? parsed.data[0].embedding : new List<double>();
                var result = new float[emb.Count];
                for (int i = 0; i < emb.Count; i++) result[i] = (float)emb[i];
                return result;
            }
        }

        [DataContract]
        private class EmbeddingsResponse
        {
            [DataMember]
            public List<EmbeddingData> data { get; set; }
        }

        [DataContract]
        private class EmbeddingData
        {
            [DataMember]
            public List<double> embedding { get; set; }
        }

        private static string JsonEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length + 16);
            foreach (var ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 32)
                        {
                            sb.AppendFormat("\\u{0:X4}", (int)ch);
                        }
                        else
                        {
                            sb.Append(ch);
                        }
                        break;
                }
            }
            return sb.ToString();
        }

        private static byte[] ToBytes(IReadOnlyList<float> vec)
        {
            var bytes = new byte[vec.Count * sizeof(float)];
            Buffer.BlockCopy((vec as float[]) ?? new List<float>(vec).ToArray(), 0, bytes, 0, bytes.Length);
            return bytes;
        }

        private static float[] FromBytes(byte[] bytes)
        {
            var floats = new float[bytes.Length / sizeof(float)];
            Buffer.BlockCopy(bytes, 0, floats, 0, bytes.Length);
            return floats;
        }

        private static double Cosine(IReadOnlyList<float> a, IReadOnlyList<float> b)
        {
            if (a.Count != b.Count) return -1.0; // dimension mismatch safeguard
            double dot = 0, na = 0, nb = 0;
            for (int i = 0; i < a.Count; i++)
            {
                var av = a[i];
                var bv = b[i];
                dot += av * bv;
                na += av * av;
                nb += bv * bv;
            }
            return dot / (Math.Sqrt(na) * Math.Sqrt(nb) + 1e-12);
        }
    }
}
