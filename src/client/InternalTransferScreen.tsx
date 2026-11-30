import React, { useMemo, useRef, useState } from 'react';
import { Pressable, Text, TextInput, View } from 'react-native';
import { bankingClient, signStepUp, type StepUpChallenge } from './bankingClient';
import { generateDeviceKeyPair } from './deviceKeyManager';
import { StepUpModal } from './StepUpModal';

const API_BASE = process.env.EXPO_PUBLIC_API_BASE_URL ?? 'http://localhost:5000';

type Mode = 'internal' | 'external';

type PendingStepUp = {
  challenge: StepUpChallenge;
  resolve: (signed: { nonce: string; signatureBase64: string }) => void;
  reject: (err: unknown) => void;
};

export function InternalTransferScreen() {
  const [mode, setMode] = useState<Mode>('internal');
  const [sender, setSender] = useState('aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa');
  const [receiver, setReceiver] = useState('bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb');
  const [transit, setTransit] = useState('22222222-2222-2222-2222-222222222222');
  const [settlement, setSettlement] = useState('44444444-4444-4444-4444-444444444444');
  const [fee, setFee] = useState('11111111-1111-1111-1111-111111111111');
  const [iban, setIban] = useState('GB33BUKB20201555555555');
  const [rail, setRail] = useState('FAST');
  const [amount, setAmount] = useState('100.00');
  const [status, setStatus] = useState<string | null>(null);
  const [pending, setPending] = useState<PendingStepUp | null>(null);

  const keyPairRef = useRef<{ privateKey: CryptoKey } | null>(null);

  const ensureKeyPair = async () => {
    if (!keyPairRef.current) {
      const kp = await generateDeviceKeyPair('demo-device');
      keyPairRef.current = kp;
    }
    return keyPairRef.current;
  };

  const amountMinor = useMemo(() => {
    const n = Number(amount.replace(',', '.'));
    return Number.isFinite(n) ? Math.round(n * 100) : 0;
  }, [amount]);

  const submit = async () => {
    setStatus('Submitting…');
    try {
      const kp = await ensureKeyPair();
      const stepUp = (challenge: StepUpChallenge) =>
        new Promise<{ nonce: string; signatureBase64: string }>((resolve, reject) => {
          setPending({ challenge, resolve, reject });
        });

      if (mode === 'internal') {
        const result = await bankingClient.request<any>(API_BASE, '/api/v1/transfers/internal', {
          method: 'POST',
          idempotent: true,
          body: {
            senderAccountId: sender,
            receiverAccountId: receiver,
            feeAccountId: fee,
            amountMinorUnits: amountMinor,
            feeMinorUnits: 0,
            currency: 'PKR',
            narrative: 'RNW internal transfer',
          },
          stepUp,
        });
        setStatus(`OK: ${result.transactionId ?? JSON.stringify(result)}`);
      } else {
        const result = await bankingClient.request<any>(API_BASE, '/api/v1/transfers/external', {
          method: 'POST',
          idempotent: true,
          body: {
            senderAccountId: sender,
            transitAccountId: transit,
            settlementAccountId: settlement,
            feeAccountId: fee,
            beneficiaryIban: iban,
            railName: rail,
            amountMinorUnits: amountMinor,
            feeMinorUnits: 0,
            currency: 'PKR',
          },
          stepUp: async (challenge) => {
            const signed = await stepUp(challenge);
            return signed;
          },
        });
        setStatus(`OK: ${result.transferId ?? JSON.stringify(result)}`);
      }
    } catch (e: any) {
      setStatus(`FAILED: ${e?.errorCode ?? e?.message ?? String(e)}`);
    } finally {
      setPending(null);
    }
  };

  const approveStepUp = async () => {
    if (!pending) return;
    const kp = await ensureKeyPair();
    const signed = await signStepUp(kp.privateKey, pending.challenge);
    pending.resolve(signed);
  };

  return (
    <View style={{ gap: 10 }}>
      <View style={{ flexDirection: 'row', gap: 8 }}>
        <ModeButton label="Internal" active={mode === 'internal'} onPress={() => setMode('internal')} />
        <ModeButton label="External (step-up)" active={mode === 'external'} onPress={() => setMode('external')} />
      </View>

      <Field label="Sender account" value={sender} onChange={setSender} />
      {mode === 'internal' ? (
        <Field label="Receiver account" value={receiver} onChange={setReceiver} />
      ) : (
        <>
          <Field label="Transit account" value={transit} onChange={setTransit} />
          <Field label="Settlement account" value={settlement} onChange={setSettlement} />
          <Field label="Beneficiary IBAN" value={iban} onChange={setIban} />
          <Field label="Rail" value={rail} onChange={setRail} />
        </>
      )}
      <Field label="Fee account" value={fee} onChange={setFee} />
      <Field label="Amount (major units)" value={amount} onChange={setAmount} keyboardType="decimal-pad" />

      <Pressable onPress={submit} style={{ backgroundColor: '#111827', padding: 12, borderRadius: 8 }}>
        <Text style={{ color: 'white', textAlign: 'center', fontWeight: '600' }}>Send</Text>
      </Pressable>

      {status ? <Text selectable>{status}</Text> : null}

      <StepUpModal
        visible={pending !== null}
        challenge={pending?.challenge ?? null}
        onApprove={() => {
          approveStepUp().catch((e) => pending?.reject(e));
          setPending(null);
        }}
        onCancel={() => {
          pending?.reject(new Error('STEP_UP_CANCELLED'));
          setPending(null);
        }}
      />
    </View>
  );
}

function ModeButton({ label, active, onPress }: { label: string; active: boolean; onPress: () => void }) {
  return (
    <Pressable
      onPress={onPress}
      style={{ paddingVertical: 8, paddingHorizontal: 12, borderRadius: 8, backgroundColor: active ? '#111827' : '#e5e7eb' }}
    >
      <Text style={{ color: active ? 'white' : '#111827' }}>{label}</Text>
    </Pressable>
  );
}

function Field({
  label,
  value,
  onChange,
  keyboardType,
}: {
  label: string;
  value: string;
  onChange: (v: string) => void;
  keyboardType?: 'decimal-pad';
}) {
  return (
    <View style={{ gap: 4 }}>
      <Text style={{ fontSize: 12, color: '#6b7280' }}>{label}</Text>
      <TextInput
        value={value}
        onChangeText={onChange}
        keyboardType={keyboardType}
        autoCapitalize="none"
        style={{ borderWidth: 1, borderColor: '#d1d5db', borderRadius: 8, padding: 10 }}
      />
    </View>
  );
}
