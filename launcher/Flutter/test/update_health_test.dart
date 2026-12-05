import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:purplemagic/main.dart';

void main() {
  test('closed stderr still disposes the model and exits with code 2', () async {
    const failure = FileSystemException(
      'writeFrom failed',
      '',
      OSError('The pipe is being closed', 232),
    );
    for (final asynchronous in [false, true]) {
      final calls = <String>[];
      await exitFailedUpdateHealth(
        report: () {
          calls.add('report');
          if (asynchronous) return Future<void>.error(failure);
          throw failure;
        },
        dispose: () => calls.add('dispose'),
        terminate: (code) => calls.add('exit:$code'),
      );
      expect(calls, ['report', 'dispose', 'exit:2']);
    }
  });
}
