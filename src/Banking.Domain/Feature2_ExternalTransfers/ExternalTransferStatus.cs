namespace Banking.Domain.Feature2_ExternalTransfers;

public enum ExternalTransferStatus
{
    Created = 1,
    FundsReserved = 2,
    Submitted = 3,
    Accepted = 4,
    Unknown = 5,
    Settled = 6,
    Completed = 7,
    Rejected = 8,
    Reversed = 9
}
