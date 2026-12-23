"""ANN query defaults shared by Memory and RAG."""

MAX_ANN_CANDIDATES = 10_000


def default_ann_candidates(limit: int) -> int:
    """Apply MongoDB's recommended starting ratio to the vector stage limit."""
    return min(20 * limit, MAX_ANN_CANDIDATES)
