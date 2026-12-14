CREATE TABLE IF NOT EXISTS inference_work_messages (
    WorkId TEXT NOT NULL REFERENCES inference_work_inboxes(WorkId) ON DELETE CASCADE,
    MessageId TEXT NOT NULL CHECK(length(MessageId)=36 AND MessageId=upper(MessageId)),
    MessageOrder INTEGER NOT NULL CHECK(typeof(MessageOrder)='integer' AND MessageOrder > 0),
    SubmittedDigest BLOB NOT NULL CHECK(typeof(SubmittedDigest)='blob' AND length(SubmittedDigest)=32),
    StoredPayload BLOB NULL CHECK(StoredPayload IS NULL OR (typeof(StoredPayload)='blob' AND length(StoredPayload)>0)),
    StateCode INTEGER NOT NULL CHECK(typeof(StateCode)='integer' AND StateCode IN(1,2,3,4,5)),
    UserEntryId TEXT NULL UNIQUE CHECK(UserEntryId IS NULL OR (length(UserEntryId)=36 AND UserEntryId=upper(UserEntryId))),
    AttemptId TEXT NULL CHECK(AttemptId IS NULL OR (length(AttemptId)=36 AND AttemptId=upper(AttemptId))),
    PRIMARY KEY(WorkId, MessageId),
    UNIQUE(WorkId, MessageOrder),
    CHECK ((StateCode=2)=(UserEntryId IS NOT NULL) AND (StateCode=2)=(AttemptId IS NOT NULL)),
    CHECK ((StateCode=2)=(StoredPayload IS NULL))
);
