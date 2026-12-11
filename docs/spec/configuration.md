# Configuration

## Environment variables

Samples and integration tests should use consistent environment variables:

| Variable | Purpose |
| --- | --- |
| `MONGODB_URI` | MongoDB connection string |
| `MONGODB_DATABASE` | Database containing integration collections |
| `MONGODB_MEMORY_COLLECTION` | Memory collection |
| `MONGODB_RAG_COLLECTION` | Knowledge/RAG collection |
| `MONGODB_MEMORY_VECTOR_INDEX` | Memory Vector Search index |
| `MONGODB_RAG_VECTOR_INDEX` | RAG Vector Search index |
| `MONGODB_RAG_SEARCH_INDEX` | RAG Search index |
| `MONGODB_TEST_DATABASE` | Optional isolated integration-test database |

Applications configure chat models and client-side embedding models through their chosen model providers. In Python
[Automated Embedding mode](features/index-management.md#vector-search-embedding-modes), set
`automated_embedding_model` on the MongoDB provider or its options to select the model used by the Vector Search index.

Connection strings and credentials must never be committed. Samples must fail with clear setup guidance when required
variables are absent.
