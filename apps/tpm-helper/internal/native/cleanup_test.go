package native

import (
	"errors"
	"reflect"
	"testing"
)

func TestCleanupRequiresOwnershipReopensAndDoesNotDoubleFree(t *testing.T) {
	var calls []uintptr
	reopen := func() (uintptr, error) { calls = append(calls, 2); return 20, nil }
	deleteKey := func(handle uintptr) error { calls = append(calls, handle+100); return nil }
	release := func(handle uintptr) { calls = append(calls, handle) }
	if cleanupCreated(false, 10, reopen, deleteKey, release) == nil || len(calls) != 0 {
		t.Fatal("unowned key touched")
	}
	if err := cleanupCreated(true, 10, reopen, deleteKey, release); err != nil {
		t.Fatal(err)
	}
	if !reflect.DeepEqual(calls, []uintptr{10, 2, 120}) {
		t.Fatal(calls)
	}
	calls = nil
	deleteKey = func(handle uintptr) error { calls = append(calls, handle+100); return errors.New("native failure") }
	if cleanupCreated(true, 10, reopen, deleteKey, release) == nil {
		t.Fatal("failure ignored")
	}
	if !reflect.DeepEqual(calls, []uintptr{10, 2, 120, 20}) {
		t.Fatal(calls)
	}
}
