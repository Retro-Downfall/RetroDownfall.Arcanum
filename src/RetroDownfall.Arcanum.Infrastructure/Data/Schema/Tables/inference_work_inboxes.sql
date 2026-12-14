CREATE TABLE IF NOT EXISTS inference_work_inboxes (
    WorkId TEXT PRIMARY KEY NOT NULL CHECK(length(WorkId)=36 AND WorkId=upper(WorkId)),
    SessionId TEXT NULL REFERENCES Sessions(Id) ON DELETE CASCADE CHECK(SessionId IS NULL OR (length(SessionId)=36 AND SessionId=upper(SessionId))),
    OwnerBootId TEXT NOT NULL CHECK(length(OwnerBootId)=36 AND OwnerBootId=upper(OwnerBootId)),
    CanAccept INTEGER NOT NULL CHECK(typeof(CanAccept)='integer' AND CanAccept IN(0,1))
);
