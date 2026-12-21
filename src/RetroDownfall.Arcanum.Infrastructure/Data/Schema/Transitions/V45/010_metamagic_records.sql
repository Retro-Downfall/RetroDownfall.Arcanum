CREATE TABLE IF NOT EXISTS metamagic_records (
    Kind TEXT NOT NULL CHECK(Kind IN ('workload','qualification','evidence','selection','command')),
    RecordId TEXT NOT NULL CHECK(length(RecordId) BETWEEN 1 AND 64),
    Generation INTEGER NOT NULL CHECK(Generation >= 0),
    Payload BLOB NOT NULL CHECK(length(Payload) BETWEEN 1 AND CASE WHEN Kind='evidence' THEN 10485760 ELSE 1048576 END),
    PRIMARY KEY(Kind, RecordId)
) WITHOUT ROWID;
