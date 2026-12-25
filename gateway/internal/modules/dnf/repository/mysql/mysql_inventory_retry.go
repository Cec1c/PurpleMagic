package mysql

import (
	"context"
	"errors"
	"math/rand"
	"time"

	driver "github.com/go-sql-driver/mysql"
)

const managementTxMaxAttempts = 5

type managementTxCommitError struct{ err error }

func (e managementTxCommitError) Error() string { return e.err.Error() }
func (e managementTxCommitError) Unwrap() error { return e.err }

func transientManagementError(err error) bool {
	var failure *driver.MySQLError
	if !errors.As(err, &failure) {
		return false
	}
	switch failure.Number {
	case 1213, 1020, 1205:
		return true
	default:
		return false
	}
}

// retryManagementTx retries only errors for which MariaDB/MySQL rolled back
// the transaction before commit. The bounded backoff includes jitter so
// concurrent management requests do not re-contend on the same schedule.
func retryManagementTx(ctx context.Context, run func() error) error {
	if ctx == nil {
		ctx = context.Background()
	}
	for attempt := 0; attempt < managementTxMaxAttempts; attempt++ {
		if err := ctx.Err(); err != nil {
			return err
		}
		err := run()
		var committed managementTxCommitError
		if err == nil || errors.As(err, &committed) || !transientManagementError(err) || attempt == managementTxMaxAttempts-1 {
			return err
		}
		base := 20 * time.Millisecond * time.Duration(1<<attempt)
		if base > 250*time.Millisecond {
			base = 250 * time.Millisecond
		}
		jitter := time.Duration(rand.Int63n(int64(base/2) + 1))
		timer := time.NewTimer(base + jitter)
		select {
		case <-ctx.Done():
			timer.Stop()
			return ctx.Err()
		case <-timer.C:
		}
	}
	return ctx.Err()
}

func retryInventoryDeadlock(ctx context.Context, run func() error) error {
	return retryManagementTx(ctx, run)
}
