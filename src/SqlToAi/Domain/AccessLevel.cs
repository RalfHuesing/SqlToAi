namespace SqlToAi.Domain;

public enum AccessLevel
{
    None = 0,

    SchemaOnly = 1,

    ReadOnlyAnonymized = 2,

    ReadOnly = 3,

    ReadWrite = 4,

    ReadWriteAnonymized = 5
}
