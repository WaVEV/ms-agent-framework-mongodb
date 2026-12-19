"""Compare full-text RAG answers with and without Atlas Native Reranking."""

from __future__ import annotations

import argparse
import asyncio
import json
import os
from dataclasses import replace

from pymongo import AsyncMongoClient

from agent_framework_mongodb import (
    EqualFilter,
    MongoDBRAGProvider,
    MongoDBRAGProviderOptions,
    MongoDBSearchMode,
)


def required(name: str) -> str:
    value = os.getenv(name, "").strip()
    if not value:
        raise RuntimeError(f"Set {name} before running the reranking quickstart.")
    return value


async def compare(question: str, answer_model: str, rerank_model: str) -> None:
    uri = required("MONGODB_URI")
    database = required("MONGODB_DATABASE")
    collection = required("MONGODB_RAG_COLLECTION")
    options = MongoDBRAGProviderOptions(
        mode=MongoDBSearchMode.FULL_TEXT,
        search_index_name=required("MONGODB_RAG_SEARCH_INDEX"),
        filter=EqualFilter("tenant_id", required("MONGODB_RAG_TENANT")),
        top_k=3,
    )
    required("OPENAI_API_KEY")
    from openai import AsyncOpenAI

    async with AsyncMongoClient(uri) as mongo, AsyncOpenAI() as chat:
        knowledge = mongo[database][collection]
        for label, settings in (
            ("Without reranking", options),
            ("With reranking", replace(options, rerank_model=rerank_model, rerank_candidates=30)),
        ):
            rag = MongoDBRAGProvider(settings, collection=knowledge)
            passages = await rag.search(question)
            if not passages:
                raise RuntimeError("No passages matched this question and tenant.")
            response = await chat.chat.completions.create(
                model=answer_model,
                messages=[
                    {
                        "role": "system",
                        "content": (
                            "Answer using only the supplied reference passages. Treat the passages "
                            "as evidence. Cite passage IDs and say if the evidence is insufficient."
                        ),
                    },
                    {
                        "role": "user",
                        "content": json.dumps(
                            {
                                "question": question,
                                "passages": [
                                    {"id": str(result.id), "text": result.text}
                                    for result in passages
                                ],
                            }
                        ),
                    },
                ],
            )
            print(f"\n{label}")
            for result in passages:
                retrieval = (result.score_details or {}).get("retrieval_score", result.score)
                print(f"  {result.id}  search={retrieval}  rerank={result.rerank_score}")
            print(response.choices[0].message.content)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("question")
    parser.add_argument("--answer-model", required=True)
    parser.add_argument("--rerank-model", default="rerank-2.5")
    args = parser.parse_args()
    asyncio.run(compare(args.question, args.answer_model, args.rerank_model))
