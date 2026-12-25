package adminops

import (
	"context"
	"errors"
	"testing"
	"time"

	"dnf90.local/gateway/internal/modules/dnf/repository"
)

type narrowCurrencyRepo struct {
	record      repository.AccountRecord
	fullReads   int
	narrowReads int
	saved       repository.AccountRecord
}

func (r *narrowCurrencyRepo) Load(context.Context, string) (repository.AccountRecord, bool, error) {
	r.fullReads++
	return repository.AccountRecord{}, false, errors.New("full account load must not be used")
}
func (r *narrowCurrencyRepo) Save(context.Context, repository.AccountRecord) error { return nil }
func (r *narrowCurrencyRepo) LoadAccountCurrency(context.Context, string) (repository.AccountRecord, bool, error) {
	r.narrowReads++
	return repository.CloneAccount(r.record), true, nil
}
func (r *narrowCurrencyRepo) SaveAccountCurrency(_ context.Context, a repository.AccountRecord) error {
	r.saved = repository.CloneAccount(a)
	return nil
}

type narrowCurrencyReceipts struct{ values map[string][]byte }

func (r *narrowCurrencyReceipts) Load(_ context.Context, key string) ([]byte, bool, error) {
	v, ok := r.values[key]
	return v, ok, nil
}
func (r *narrowCurrencyReceipts) Append(_ context.Context, key string, value []byte) error {
	r.values[key] = append([]byte(nil), value...)
	return nil
}

type narrowCurrencyUOW struct {
	repo     *narrowCurrencyRepo
	receipts *narrowCurrencyReceipts
}

func (u *narrowCurrencyUOW) WithinAccountManagement(ctx context.Context, _ string, fn func(repository.AccountRepository, repository.ManagementReceiptStore) error) error {
	return fn(u.repo, u.receipts)
}
func (u *narrowCurrencyUOW) AccountManagementLog(context.Context, string, int64, int) ([]repository.ManagementLogRow, error) {
	return nil, nil
}

func TestAdjustCurrencyUsesNarrowWalletRead(t *testing.T) {
	repo := &narrowCurrencyRepo{record: repository.AccountRecord{
		AccountID: "wallet:1",
		Metadata:  map[string]string{"account_cera": "100", "gm_currency_sequence_v1": "0"},
		UpdatedAt: time.Now().UTC(),
	}}
	uow := &narrowCurrencyUOW{repo: repo, receipts: &narrowCurrencyReceipts{values: map[string][]byte{}}}
	command := CurrencyCommand{
		AccountID: "wallet:1", Currency: "cera", Amount: "25", Reason: "test", Actor: "tester", Key: "currency-narrow-read-01",
	}
	command.Revision = CurrencyRevision(repo.record)
	if _, err := AdjustCurrency(context.Background(), uow, command); err != nil {
		t.Fatal(err)
	}
	if repo.narrowReads != 1 || repo.fullReads != 0 {
		t.Fatalf("narrow reads=%d full reads=%d", repo.narrowReads, repo.fullReads)
	}
}
