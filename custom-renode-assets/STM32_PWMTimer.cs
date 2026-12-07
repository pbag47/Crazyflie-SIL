//
// STM32_PWMTimer.cs : squelette pour le SIL Crazyflie sous Renode
//
// Modèle minimal d'un timer généraliste STM32F4 (TIM2..TIM5) utilisé en PWM :
//   - bloc de registres lisibles/écrivables (le firmware peut les relire),
//   - AUCUNE entrée d'horloge, donc aucun évènement de débordement coûteux,
//   - recalcul du rapport cyclique à chaque écriture de CR1, CCMRx, CCER, ARR ou CCRx,
//   - publication du rapport cyclique via l'évènement DutyCycleChanged.
//
// ---------------------------------------------------------------------------
//
// Limits:
//   - no interrupts, no DMA ;
//   - CNT always 0 ;
//   - CCRx pris en compte immédiatement (pas de préchargement) ;
//   - seuls les modes de sortie PWM1 (0b110) et PWM2 (0b111) sont gérés ;
//   - CCER : CCxE (sortie activée) et CCxP (polarité) sont gérés, pas CCxNP.
// ---------------------------------------------------------------------------

using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Timers
{
    public class STM32_PWMTimer : BasicDoubleWordPeripheral, IKnownSize
    {
        public STM32_PWMTimer(IMachine machine) : base(machine)
        {
            DefineRegisters();
        }

        public override void Reset()
        {
            base.Reset();
            for(var i = 0; i < ChannelCount; i++)
            {
                dutyCycles[i] = 0.0;
            }
        }

        // Rapport cyclique courant d'un canal (1 à 4), entre 0.0 et 1.0.
        public double GetDutyCycle(int channel)
        {
            return dutyCycles[channel - 1];
        }

        // Levé quand le rapport cyclique d'un canal change : (canal 1..4, rapport 0.0..1.0).
        // Attention : appelé depuis le thread CPU, donc à garder léger côté abonné.
        public event Action<int, double> DutyCycleChanged;

        public long Size => 0x400;

        private void DefineRegisters()
        {
            // CR1 : CEN (bit 0) indique si le timer compte, donc si les sorties sont actives.
            Registers.Control1.Define(this)
                .WithFlag(0, out counterEnabled, name: "CEN")
                .WithValueField(1, 31, name: "CR1_other")
                .WithWriteCallback((_, __) => UpdateDutyCycles());

            DefineStorageRegister(Registers.Control2);
            DefineStorageRegister(Registers.SlaveModeControl);
            DefineStorageRegister(Registers.InterruptEnable);
            DefineStorageRegister(Registers.Status);

            // EGR : écriture seule, aucun effet dans ce modèle.
            Registers.EventGeneration.Define(this)
                .WithValueField(0, 32, FieldMode.Write, name: "EGR");

            DefineCompareMode(Registers.CaptureCompareMode1, 0);
            DefineCompareMode(Registers.CaptureCompareMode2, 2);

            // CCER : par canal i (0..3), CCiE = bit 4i, CCiP = bit 4i+1.
            var ccer = Registers.CaptureCompareEnable.Define(this);
            for(var i = 0; i < ChannelCount; i++)
            {
                ccer.WithFlag(4 * i, out outputEnabled[i], name: $"CC{i + 1}E")
                    .WithFlag(4 * i + 1, out outputPolarity[i], name: $"CC{i + 1}P")
                    .WithValueField(4 * i + 2, 2, name: $"CC{i + 1}_other");
            }
            ccer.WithValueField(16, 16, name: "CCER_upper")
                .WithWriteCallback((_, __) => UpdateDutyCycles());

            // CNT : toujours 0 (TODO : calculer depuis le temps virtuel si le firmware le lit).
            Registers.Counter.Define(this)
                .WithValueField(0, 32, valueProviderCallback: _ => 0, name: "CNT");

            DefineStorageRegister(Registers.Prescaler);

            Registers.AutoReload.Define(this, 0xFFFFFFFF)
                .WithValueField(0, 32, out autoReload, name: "ARR")
                .WithWriteCallback((_, __) => UpdateDutyCycles());

            for(var i = 0; i < ChannelCount; i++)
            {
                var register = (Registers)((long)Registers.CaptureCompare1 + 4 * i);
                register.Define(this)
                    .WithValueField(0, 32, out compareValues[i], name: $"CCR{i + 1}")
                    .WithWriteCallback((_, __) => UpdateDutyCycles());
            }

            DefineStorageRegister(Registers.DmaControl);
            DefineStorageRegister(Registers.DmaAddress);
            DefineStorageRegister(Registers.Option);
        }

        // Un registre 32 bits simple : on mémorise ce que le firmware écrit.
        private void DefineStorageRegister(Registers register, uint resetValue = 0)
        {
            register.Define(this, resetValue)
                .WithValueField(0, 32, name: register.ToString());
        }

        // CCMR1 (canaux 1 et 2) ou CCMR2 (canaux 3 et 4).
        // Disposition : bits 0-3 CCxS/OCxFE/OCxPE, 4-6 OCxM, 7-11 OCxCE + CC(x+1)S/FE/PE,
        // 12-14 OC(x+1)M, 15-31 le reste.
        private void DefineCompareMode(Registers register, int firstChannel)
        {
            register.Define(this)
                .WithValueField(0, 4, name: "OCx_low")
                .WithValueField(4, 3, out ocMode[firstChannel], name: $"OC{firstChannel + 1}M")
                .WithValueField(7, 5, name: "OCx_mid")
                .WithValueField(12, 3, out ocMode[firstChannel + 1], name: $"OC{firstChannel + 2}M")
                .WithValueField(15, 17, name: "OCx_upper")
                .WithWriteCallback((_, __) => UpdateDutyCycles());
        }

        private void UpdateDutyCycles()
        {
            var period = autoReload.Value + 1UL;
            for(var i = 0; i < ChannelCount; i++)
            {
                var duty = ComputeDutyCycle(i, period);
                if(Math.Abs(duty - dutyCycles[i]) < 1e-12)
                {
                    continue;
                }
                dutyCycles[i] = duty;
                this.Log(LogLevel.Noisy, "Channel {0}: duty cycle = {1:P2}", i + 1, duty);
                DutyCycleChanged?.Invoke(i + 1, duty);
            }
        }

        private double ComputeDutyCycle(int channel, ulong period)
        {
            if(!counterEnabled.Value || !outputEnabled[channel].Value)
            {
                return 0.0;
            }

            var ratio = Math.Min((double)compareValues[channel].Value / period, 1.0);
            double duty;
            switch(ocMode[channel].Value)
            {
                case 6: // PWM mode 1 : sortie active tant que CNT < CCR
                    duty = ratio;
                    break;
                case 7: // PWM mode 2 : sortie inactive tant que CNT < CCR
                    duty = 1.0 - ratio;
                    break;
                default:
                    return 0.0; // autres modes : non gérés
            }

            // Polarité CCxP : sortie inversée, donc fraction du temps à l'état haut = 1 - duty.
            return outputPolarity[channel].Value ? 1.0 - duty : duty;
        }

        private const int ChannelCount = 4;

        private readonly double[] dutyCycles = new double[ChannelCount];
        private readonly IFlagRegisterField[] outputEnabled = new IFlagRegisterField[ChannelCount];
        private readonly IFlagRegisterField[] outputPolarity = new IFlagRegisterField[ChannelCount];
        private readonly IValueRegisterField[] ocMode = new IValueRegisterField[ChannelCount];
        private readonly IValueRegisterField[] compareValues = new IValueRegisterField[ChannelCount];
        private IFlagRegisterField counterEnabled;
        private IValueRegisterField autoReload;

        // Offsets d'un timer généraliste STM32F4 (TIM2..TIM5).
        private enum Registers : long
        {
            Control1 = 0x00,
            Control2 = 0x04,
            SlaveModeControl = 0x08,
            InterruptEnable = 0x0C,
            Status = 0x10,
            EventGeneration = 0x14,
            CaptureCompareMode1 = 0x18,
            CaptureCompareMode2 = 0x1C,
            CaptureCompareEnable = 0x20,
            Counter = 0x24,
            Prescaler = 0x28,
            AutoReload = 0x2C,
            CaptureCompare1 = 0x34,
            CaptureCompare2 = 0x38,
            CaptureCompare3 = 0x3C,
            CaptureCompare4 = 0x40,
            DmaControl = 0x48,
            DmaAddress = 0x4C,
            Option = 0x50,
        }
    }
}

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    using Antmicro.Renode.Logging;
    using Antmicro.Renode.Peripherals.Timers;

    // Exemple de consommateur : relie les canaux PWM aux 4 moteurs du Crazyflie.
    // Squelette à adapter : brancher MotorDutyChanged sur ton modèle de moteur,
    // sur le pont vers Godot, etc.
    public class CF_PwmMotors : IPeripheral
    {
        public CF_PwmMotors(STM32_PWMTimer tim2, STM32_PWMTimer tim4)
        {
            // Correspondance (timer, canal) -> moteur, de mémoire :
            //   M1 = TIM2 CH2, M2 = TIM2 CH4, M3 = TIM2 CH1, M4 = TIM4 CH4.
            // À VÉRIFIER dans motors.c / le schéma du Crazyflie 2.1.
            tim2.DutyCycleChanged += (channel, duty) =>
            {
                switch(channel)
                {
                    case 2: SetMotor(1, duty); break;
                    case 4: SetMotor(2, duty); break;
                    case 1: SetMotor(3, duty); break;
                }
            };
            tim4.DutyCycleChanged += (channel, duty) =>
            {
                if(channel == 4)
                {
                    SetMotor(4, duty);
                }
            };
        }

        public void Reset()
        {
            for(var i = 0; i < motorDuty.Length; i++)
            {
                motorDuty[i] = 0.0;
            }
        }

        // Rapport cyclique du moteur 1..4, entre 0.0 et 1.0.
        public double GetMotorDuty(int motor)
        {
            return motorDuty[motor - 1];
        }

        // (moteur 1..4, rapport cyclique 0.0..1.0)
        public event Action<int, double> MotorDutyChanged;

        private void SetMotor(int motor, double duty)
        {
            motorDuty[motor - 1] = duty;
            this.Log(LogLevel.Noisy, "Motor M{0}: duty cycle = {1:P2}", motor, duty);
            MotorDutyChanged?.Invoke(motor, duty);
        }

        private readonly double[] motorDuty = new double[4];
    }
}
