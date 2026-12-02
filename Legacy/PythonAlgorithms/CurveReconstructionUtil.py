"""测井曲线重构算法。

用途：根据已有测井曲线补全或预测目标曲线。
类型：测井曲线重构 / 回归预测。
核心模型：PyTorch LSTM 与 XGBoost。
输出：按深度对齐的重构曲线。
"""

import time
import math
import gc
from typing import Dict, Any, List

import numpy as np
import pandas as pd
import warnings
import random
import xgboost as xgb
from xgboost import XGBRegressor
import optuna
import torch
from torch import nn
from torch.utils.data import DataLoader, TensorDataset

from sklearn.preprocessing import MinMaxScaler
from sklearn.metrics import mean_squared_error
import joblib
import os
import uuid
from .support import AlgorithmsTypeEnum, KldException, ModelService, ModelTrainWell, get_config, kld, sse_manager

seed = 42
np.random.seed(seed)
random.seed(seed)
torch.manual_seed(seed)

warnings.filterwarnings('ignore')


class TorchLSTMNetwork(nn.Module):
    def __init__(self, input_size, hidden_sizes, dropout=0.2):
        super().__init__()
        layers = []
        current_size = input_size
        for hidden_size in hidden_sizes:
            layers.append(nn.LSTM(current_size, hidden_size, batch_first=True))
            current_size = hidden_size

        self.layers = nn.ModuleList(layers)
        self.dropout = nn.Dropout(dropout)
        self.output = nn.Linear(current_size, 1)

    def forward(self, x):
        for layer in self.layers:
            x, _ = layer(x)
        x = self.dropout(x[:, -1, :])
        return self.output(x)


class TorchLSTMRegressor:
    def __init__(self, input_shape, hidden_sizes, epochs=100, batch_size=32, learning_rate=0.001):
        self.input_shape = input_shape
        self.hidden_sizes = list(hidden_sizes)
        self.epochs = int(epochs)
        self.batch_size = int(batch_size)
        self.learning_rate = learning_rate
        self.device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
        self.model = TorchLSTMNetwork(input_shape[1], self.hidden_sizes).to(self.device)

    def fit(self, x_train, y_train, epochs=None, batch_size=None, verbose=0, **kwargs):
        if epochs is not None:
            self.epochs = int(epochs)
        if batch_size is not None:
            self.batch_size = int(batch_size)

        x_tensor = torch.as_tensor(x_train, dtype=torch.float32)
        y_tensor = torch.as_tensor(y_train, dtype=torch.float32).reshape(-1, 1)
        loader = DataLoader(TensorDataset(x_tensor, y_tensor), batch_size=self.batch_size, shuffle=True)
        criterion = nn.MSELoss()
        optimizer = torch.optim.Adam(self.model.parameters(), lr=self.learning_rate)

        self.model.train()
        for _ in range(self.epochs):
            for batch_x, batch_y in loader:
                batch_x = batch_x.to(self.device)
                batch_y = batch_y.to(self.device)
                optimizer.zero_grad()
                loss = criterion(self.model(batch_x), batch_y)
                loss.backward()
                optimizer.step()
        return self

    def predict(self, x_data):
        self.model.eval()
        x_tensor = torch.as_tensor(x_data, dtype=torch.float32).to(self.device)
        with torch.no_grad():
            prediction = self.model(x_tensor).cpu().numpy()
        return prediction

    def save(self, model_path):
        torch.save(
            {
                "input_shape": self.input_shape,
                "hidden_sizes": self.hidden_sizes,
                "epochs": self.epochs,
                "batch_size": self.batch_size,
                "learning_rate": self.learning_rate,
                "state_dict": self.model.state_dict(),
            },
            model_path,
        )

    @classmethod
    def load(cls, model_path):
        checkpoint = torch.load(model_path, map_location="cpu")
        regressor = cls(
            checkpoint["input_shape"],
            checkpoint["hidden_sizes"],
            checkpoint.get("epochs", 1),
            checkpoint.get("batch_size", 32),
            checkpoint.get("learning_rate", 0.001),
        )
        regressor.model.load_state_dict(checkpoint["state_dict"])
        return regressor

class CurveReconstructionLSTMUtil(object):
    def __init__(self, hyper_params,user_id):
        self.num_neur = None  # Initialize number of layer and number of neurons in each layer/初始化隐层数和各层神经元个数
        self.batch_size = None  # Initialize batch size/初始化批数
        self.look_back =hyper_params[0]  # Initialize length of windows/初始化窗口长度
        self.epochs = hyper_params[1]  # Initialize training times/初始化训练次数
        self.selected_feature = hyper_params[2]  # Initialize the selected features/初始化选择特征
        self.train_ratio = hyper_params[3]  # Initialize the splitted ratio of training/初始化训练集分割比例
        self.feature_num = hyper_params[4]  # Initialize the number of features/初始化特征数量
        self.x_train = []  # Initialize training features of training data set/初始化训练集x部分-训练特征
        self.y_train = []  # Initialize supervisory signals of training data set/初始化训练集y部分-监督信号
        self.x_test = []  # Initialize test features of training data set/初始化测试集x部分-测试特征
        self.y_test = []  # Initialize supervisory signals of training data set/初始化测试集y部分-监督信号
        self.train_dates = []
        self.test_dates = []
        self.user_id=user_id

    # Feature selection/特征选择
    def feature_selection(self,selected_feature):
        selected_list = []

        for index, item in enumerate(selected_feature):
            if item == 1:
                selected_list.append(index)
            else:
                if index == 1:
                    selected_list.append(index)
        return selected_list

        #默认不选择第一列

    # Convert an array of values into a dataset matrix/转换数据结构，准备训练集与测试集
    def create_dataset(self,x_dataset,y_dataset,look_back):
        # 找到起始索引（所有存在的测井曲线都有值的起点）
        mask = pd.DataFrame(x_dataset).notna().all(axis=1)
        start_idx = mask.idxmax() if mask.any() else len(x_dataset)
        # df = df.iloc[start_idx:].reset_index(drop=True)

        dataX, dataY = [], []
        for i in range(start_idx,len(x_dataset) - look_back):
            x = x_dataset[i:(i + look_back), :]
            y=y_dataset[i + look_back, :]

            # 检查数据是否都不为空
            # 如果该窗口中有 NaN，则跳过
            if np.isnan(x).any() or np.isnan(y):
                # TODO 此处要考虑连续跳过，但需确认空值出现在具体哪一行，好从下一行开始进行检测。
                continue

            dataX.append(x)
            dataY.append(y)
        return np.array(dataX), np.array(dataY)

    # 预测数据集和训练数据集不同，预测数据集需要保留深度数据，保证范围的数据带深度
    # 此处的dataset需要传入深度列作为第一列
    def create_x_dataset(self,dataset,look_back):
        # 找到起始索引（所有存在的测井曲线都有值的起点）
        mask = pd.DataFrame(dataset).notna().all(axis=1)
        start_idx = mask.idxmax() if mask.any() else len(dataset)
        # df = df.iloc[start_idx:].reset_index(drop=True)

        # 加载深度
        df=pd.DataFrame(dataset.iloc[:,0],columns=['depth','x'])

        for i in range(start_idx,len(dataset) - self.look_back):
            x = dataset.iloc[i:(i + self.look_back), 1:]


            # 检查数据是否都不为空
            # 如果该窗口中有 NaN，则跳过
            x_na=x.isna().any(axis=1)
            if x_na.any():
                # TODO 此处要考虑连续跳过，但需确认空值出现在具体哪一行，好从下一行开始进行检测。
                indices=np.where(x_na==True)[0]
                last_false_index = indices[-1]
                i += last_false_index+1
                continue

            df.iat[i + start_idx + self.look_back, 1] = x.to_numpy()

        return df

    def __lstm__(self, uniqued_id):
        start_cr_a_fit_net = time.time()  # Record time

        # 模型保存路径
        model_path = 'curve_recon_' + uniqued_id + '.pt'
        input_shape = (self.x_train.shape[1], self.x_train.shape[2])

        # 加载已有模型（若存在）
        if os.path.exists(model_path):
            LSTM_model = TorchLSTMRegressor.load(model_path)
        else:
            LSTM_model = TorchLSTMRegressor(
                input_shape=input_shape,
                hidden_sizes=self.num_neur,
                epochs=self.epochs,
                batch_size=self.batch_size,
            )
            LSTM_model.fit(self.x_train, self.y_train)
            LSTM_model.save(model_path)



            end_cr_a_fit_net = time.time() - start_cr_a_fit_net
            print('创建并训练 LSTM 网络耗时: %.2f 秒' % end_cr_a_fit_net)
        #


        # 模型预测
        trainPredict = LSTM_model.predict(self.x_train)
        testPredict = LSTM_model.predict(self.x_test)
        return trainPredict, testPredict, self.y_train, self.y_test

    def __xgboost__(self, uniqued_id):
        start_time = time.time()  # Record time

        cfg=get_config()


        # 模型保存路径
        model_path = f'{cfg.model.path}\curve_recon_{uniqued_id}.json'


        # 将训练数据 reshape 成二维 (n_samples, n_features)
        X_train = self.x_train.reshape((self.x_train.shape[0], -1))
        y_train = self.y_train.flatten()

        X_test = self.x_test.reshape((self.x_test.shape[0], -1))
        y_test = self.y_test.flatten()
        if os.path.exists(model_path):
            model = XGBRegressor()
            model.load_model(model_path)
            print(f"已加载训练好的模型：{model_path}")
        else:

            params = dict(
                n_estimators=self.n_estimators,
                learning_rate=self.learning_rate,
                max_depth=self.max_depth,
                subsample=self.subsample,
                colsample_bytree=self.colsample_bytree,
                random_state=42,
                verbosity=0
            )
            model = XGBRegressor(**params)
            model.fit(X_train, y_train)

        # 模型预测
        trainPredict = model.predict(X_train).reshape(-1, 1)
        testPredict = model.predict(X_test).reshape(-1, 1)

        if not os.path.exists(os.path.dirname(model_path)):
            print(os.path.dirname(model_path))
            os.makedirs(os.path.dirname(model_path))

        model.save_model(model_path)
        # ModelService.create(self.model_entity,self.model_logging_info_entities)

        end_time = time.time()
        print("创建并训练 XGBoost 模型耗时: %.2f 秒" % (end_time - start_time))

        return trainPredict, testPredict, self.y_train, self.y_test



    def build_model(self, input_shape, neurons_list):
        return TorchLSTMRegressor(
            input_shape=input_shape,
            hidden_sizes=neurons_list,
            epochs=self.epochs or 100,
            batch_size=self.batch_size or 32,
        )

    def optimize_hyperparameters(self, feature_num, df_ga):
        print("[GA] 开始执行超参数优化...")
        start_time = time.time()
        x_scaler = MinMaxScaler().fit(df_ga.iloc[:, 1:-1])
        y_scaler = MinMaxScaler().fit(df_ga.iloc[:, -1:])
        self.best_scalers = (x_scaler, y_scaler)

        def fitness(hyper_params):
            neurons, look_back, epochs, batch_size =  hyper_params
            x_data = x_scaler.transform(df_ga.iloc[:, 1:-1])
            y_data = y_scaler.transform(df_ga.iloc[:, -1:])
            x_seq, y_seq = self.create_dataset(x_data, y_data,look_back)
            if len(x_seq) == 0:
                return float('-inf')
            # x_seq = np.reshape(x_seq, (x_seq.shape[0], look_back, feature_num - 2))
            feature_num = x_seq.shape[2]
            model = self.build_model((look_back, feature_num ), neurons)
            model.fit(x_seq, y_seq, epochs=epochs, batch_size=batch_size, verbose=0)
            y_pred = model.predict(x_seq)
            mse = mean_squared_error(y_seq, y_pred)
            return -mse

        def random_params():
            num_layers = random.randint(1, 3)
            neurons = [random.randint(16, 64) for _ in range(num_layers)]
            look_back = random.randint(5, 20)
            epochs = random.randint(50, 100)
            batch_size = random.randint(8, 64)
            return [neurons, look_back, epochs, batch_size]

        population_size = 5
        generations = 5
        mutation_rate = 0.2
        population = [random_params() for _ in range(population_size)]

        for gen in range(generations):
            print(f"\n[GA] 第 {gen + 1} 代开始 ============================")
            scores = []
            for i, ind in enumerate(population):
                print(f"[GA]  评估个体 {i + 1}/{len(population)}: {ind}")
                score = fitness(ind)
                print(f"[GA]    → MSE: {-score:.6f}")
                scores.append(score)

            sorted_pop = [x for _, x in sorted(zip(scores, population), reverse=True)]
            population = sorted_pop[:2]

            while len(population) < population_size:
                p1, p2 = random.sample(sorted_pop[:4], 2)
                cross_point = random.randint(1, len(p1) - 1)
                child = p1[:cross_point] + p2[cross_point:]

                if random.random() < mutation_rate:
                    gene_to_mutate = random.randint(0, len(child) - 1)
                    if gene_to_mutate == 0:
                        # neurons 结构是列表，要对子项变异
                        if len(child[0]) > 0:
                            neuron_idx = random.randint(0, len(child[0]) - 1)
                            child[0][neuron_idx] = random.randint(16, 128)
                    else:
                        child[gene_to_mutate] = random_params()[gene_to_mutate]


                population.append(child)

        best_params = population[0]
        print("\n[GA] 最优超参数:", best_params)
        print(f"[GA] 超参数优化总耗时: {time.time() - start_time:.2f} 秒")
        return best_params

    def optimize_TPE_hyperparameters(self, df_tpe,model_type):
        print("[TPE] 开始执行超参数优化...")
        start_time = time.time()

        # 归一化数据
        x_scaler = MinMaxScaler().fit(df_tpe.iloc[:, 1:-1])
        y_scaler = MinMaxScaler().fit(df_tpe.iloc[:, -1:])
        self.best_scalers = (x_scaler, y_scaler)

        x_data = x_scaler.transform(df_tpe.iloc[:, 1:-1])
        y_data = y_scaler.transform(df_tpe.iloc[:, -1:]).flatten()

        if model_type.lower() == "xgboost":
            def objective(trial):
                # 转为 DataFrame 方便 dropna
                data = pd.DataFrame(np.hstack([x_data, y_data.reshape(-1, 1)]))
                data = data.dropna()  # 强制再删一次 NaN

                x_no_nan = data.iloc[:, :-1].values
                y_no_nan  = data.iloc[:, -1].values
                params = {
                    "n_estimators": trial.suggest_int("n_estimators", 50, 500),
                    "max_depth": trial.suggest_int("max_depth", 3, 30),
                    "learning_rate": trial.suggest_float("learning_rate", 0.01, 0.3, log=True),
                    "subsample": trial.suggest_float("subsample", 0.6, 1.0),
                    "colsample_bytree": trial.suggest_float("colsample_bytree", 0.6, 1.0),
                    "random_state": 42,
                    "verbosity": 0
                }
                model = XGBRegressor(**params)
                model.fit( x_no_nan, y_no_nan )
                y_pred = model.predict( x_no_nan)
                mse = mean_squared_error(y_no_nan , y_pred)
                return mse

        elif model_type.lower() == "lstm":
            def objective(trial):
                look_back = self.look_back
                num_layers = trial.suggest_int("num_layers", 1, 3)
                neurons = [trial.suggest_int(f"neurons_{i}", 32, 64) for i in range(num_layers)]
                epochs = 10
                batch_size = trial.suggest_categorical("batch_size", [16, 32, 64,128])
                # 滑窗
                x_seq, y_seq = self.create_dataset(x_data, y_data.reshape(-1, 1), look_back)
                input_shape = (x_seq.shape[1], x_seq.shape[2])
                model = self.build_model(input_shape, neurons)

                model.fit(
                    x_seq, y_seq,
                    epochs=epochs,
                    batch_size=batch_size,
                    verbose=0,

                )
                y_pred = model.predict(x_seq)
                mse = mean_squared_error(y_seq, y_pred)
                return mse

        study = optuna.create_study(direction="minimize", sampler=optuna.samplers.TPESampler())
        study.optimize(objective, n_trials=20, show_progress_bar=True)

        best_params = study.best_params
        print("\n[TPE] 最优超参数:", best_params)
        print(f"[TPE] 超参数优化总耗时: {time.time() - start_time:.2f} 秒")
        return best_params
    ### 深度数据必须是第一列，需要预测的曲线为最后一列
    def train(self,model_entity,model_logging_info_entities,train_list,validation_list,param_optimization,model_type, model_train_wells:List[ModelTrainWell]=None):
        '''
        :param train_list:  用于训练的井数据，List，第一列为深度，最后一列为标签数据
        :param validation_list:  用于验证的井数据，List，第一列位深度，最后一列为标签数据
        :return: 模型的id和准确率
        '''

        # 正式环境
        # uniqued_id=user_id+"_"+uuid.uuid4()

        #本地环境
        # uniqued_id='test_12345678'



        uniqued_id = f"{model_type[0:2]}_{self.user_id}_{uuid.uuid4()}"#加上模型名字

        self.model_entity=model_entity
        self.model_entity.model_code=uniqued_id
        self.model_logging_info_entities=model_logging_info_entities

        df=None

        # 将训练数据和验证数据合并，然后归一化，保证覆盖所有值
        for i in range(len(train_list)):
            if df is None:
                df=train_list[i]
            else:
                # 避免列名不同，导致合并列增加
                df_temp=train_list[i].copy()
                df_temp.columns=df.columns.tolist()
                df=pd.concat([df,df_temp],axis=0)

        for i in range(len(validation_list)):
            if df is None:
                df=validation_list[i]
            else:
                # 避免列名不同，导致合并列增加
                df_temp=train_list[i].copy()
                df_temp.columns=df.columns.tolist()
                df=pd.concat([df,df_temp],axis=0)
        cfg=get_config()
        model_path=cfg.model.path
        if not os.path.exists(model_path):
            os.makedirs(model_path)

        x_scaler_path=f'{model_path}/x_scaler_{uniqued_id}.pkl'
        y_scaler_path=f'{model_path}/y_scaler_{uniqued_id}.pkl'

        df_x=df.iloc[:,1:-1]
        # 数据归一化,深度列不矫正
        # Normalize the dataset/标准化数据集
        x_scaler = MinMaxScaler(feature_range=(0, 1))
        x_scaler_fit = x_scaler.fit(df_x) #得到参数模型
        joblib.dump(x_scaler_fit,x_scaler_path)

        df_y=df.iloc[:,-1]
        df_y=pd.DataFrame(df_y)
        y_scaler = MinMaxScaler(feature_range=(0, 1))
        y_scaler_fit = y_scaler.fit(df_y)
        joblib.dump(y_scaler_fit,y_scaler_path)

        if model_type == 'XGBoost':
            # XGBoost直接二维特征，无滑窗
            def prepare_xgb_data(dataset_list, x_scaler_fit, y_scaler_fit):
                Xs, ys = [], []
                for dataset in dataset_list:
                    x_scaler_fit.feature_names_in_ = None
                    x_scaled = x_scaler_fit.transform(dataset.iloc[:, 1:-1])
                    y_scaler_fit.feature_names_in_ = None
                    y_scaled = y_scaler_fit.transform(pd.DataFrame(dataset.iloc[:, -1]))
                    xy = np.hstack([x_scaled, y_scaled])
                    xy_clean = xy[~np.isnan(xy).any(axis=1)]
                    if len(xy_clean) > 0:
                        Xs.append(xy_clean[:, :-1])
                        ys.append(xy_clean[:, -1])
                if Xs:
                    return np.vstack(Xs), np.hstack(ys).reshape(-1, 1)
                else:
                    return np.empty((0, x_scaled.shape[1])), np.empty((0, 1))

            # 训练/验证数据
            X_train, y_train = prepare_xgb_data(train_list, x_scaler_fit, y_scaler_fit)
            X_test, y_test = prepare_xgb_data(validation_list, x_scaler_fit, y_scaler_fit)
            self.x_train, self.y_train = X_train, y_train
            self.x_test, self.y_test = X_test, y_test

            # TPE优化用训练集（去NaN后的 DataFrame）
            if param_optimization:
                df_tpe = train_list[0].copy()
                df_tpe = pd.DataFrame(df_tpe)
                best_params = self.optimize_TPE_hyperparameters(df_tpe,model_type)
                self.n_estimators = best_params['n_estimators']
                self.learning_rate = best_params['learning_rate']
                self.max_depth = best_params['max_depth']
                self.subsample = best_params['subsample']
                self.colsample_bytree = best_params['colsample_bytree']

            else:
                # 默认参数
                self.n_estimators = 100
                self.learning_rate = 0.1
                self.max_depth = 5
                self.subsample = 0.8
                self.colsample_bytree = 0.8
            # 训练
            trainPredict, testPredict, y_train, y_test = self.__xgboost__(uniqued_id)
        # 时序模型
        else:
            # TPE优化用 train_list[0]
            self.epochs = 100#固定epochs
            # if param_optimization:
            #     df_tpe = train_list[0]
            #     best_params = self.optimize_TPE_hyperparameters(df_tpe, model_type)
            #     # 按优化结果赋值
            #     self.num_neur, self.look_back, self.batch_size = best_params
            # else:

            self.num_neur = [64, 64, 32]

            self.batch_size = 64
            x_train_list = None
            y_train_list = None
            # 依次生成，避免跨井产生数据。
            for dataset in train_list:
                x_dataset_data=x_scaler_fit.transform(dataset.iloc[:,1:-1])
                y_dataset_data=y_scaler_fit.transform(pd.DataFrame(dataset.iloc[:,-1]))
                x_train,y_train=self.create_dataset(x_dataset_data,y_dataset_data,self.look_back)
                if x_train_list is None:
                    x_train_list=x_train
                else:
                    x_train_list=np.vstack((x_train_list,x_train))

                if y_train_list is None:
                    y_train_list=y_train
                else:
                    y_train_list=np.vstack((y_train_list,y_train))
            # self.x_train=np.reshape(x_train_list, (x_train_list.shape[0], self.feature_num-2, x_train_list.shape[1]))

            self.x_train = x_train_list  # 不 reshape
            self.y_train=y_train_list

            x_test_list=None
            y_test_list=None

            for dataset in validation_list:
                x_dataset_data = x_scaler_fit.transform(dataset.iloc[:, 1:-1])
                y_dataset_data = y_scaler_fit.transform(pd.DataFrame(dataset.iloc[:, -1]))
                x_test, y_test = self.create_dataset(x_dataset_data, y_dataset_data,self.look_back)
                if x_test_list is None:
                    x_test_list=x_test
                else:
                    x_test_list=pd.concat([x_test_list,x_test],axis=0)

                if y_test_list is None:
                    y_test_list=y_test
                else:
                    y_test_list=pd.concat([y_test_list,y_test],axis=0)
            # self.x_test = np.reshape(x_test_list, (x_test_list.shape[0], self.feature_num - 2, x_test_list.shape[1]))
            self.x_test = x_test_list  # 不 reshape
            self.y_test=y_test_list

            trainPredict, testPredict, y_train, y_test = self.__lstm__(uniqued_id)  # Create and fit the LSTM network/创建并拟合LSTM网络




        testMAPE, trainPredict, testPredict, testmse, testmae = self.mape(y_scaler_fit, trainPredict, testPredict)  # Evaluate network performance/评估网络效果


        # trainPredict = y_scaler_fit.inverse_transform(trainPredict)
        # testPredict = y_scaler_fit.inverse_transform(testPredict)
        y_train_fit=y_scaler_fit.inverse_transform(y_train)
        y_test_fit=y_scaler_fit.inverse_transform(y_test)

        df_error_compare = pd.DataFrame({
            'True': y_test_fit.flatten(),
            'Pred': testPredict.flatten(),
            'Error': (y_test_fit - testPredict).flatten()
        })
        df_error_Train = pd.DataFrame({
            'True': y_train_fit.flatten(),
            'Pred': trainPredict.flatten(),
            'Error': (y_train_fit - trainPredict).flatten()
        })

        gc.collect()

        self.model_entity.score = testMAPE

        self.model_entity.evaluation_metric="mape"
        model_id = ModelService.create(self.model_entity, self.model_logging_info_entities,model_train_wells)

        model_result: Dict[str, Any] = {
            "model_id": model_id,
            "model_name":self.model_entity.model_name,
            "evaluation_metric":"mape",
            "score": testMAPE,
            'model_type': str(AlgorithmsTypeEnum.CurveReconstruction)
        }

        sse_manager.send_to_user_sync(self.user_id, model_result, "model_train_result")

        return self.model_entity.id, testMAPE, testmse, testmae, df_error_compare

    def predict(self,id,df,model_type):
        model_entity=ModelService.query_by_model_id_and_user_id(id,self.user_id)

        if model_entity is None:
            e = KldException("模型对象不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound.value)
            raise e
        model_id=model_entity.model_code
        cfg=get_config()
        model_path=cfg.model.path
        if not os.path.exists(model_path):
            e=KldException("模型文件夹不存在，请确认参数是否正确",kld.ErrorCode.ResourceNotFound.value)
            raise e
        x_scaler_id=f'{model_path}/x_scaler_{model_id}.pkl'
        if not os.path.exists(x_scaler_id):
            e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound.value)
            raise e

        y_scaler_id=f'{model_path}/y_scaler_{model_id}.pkl'
        if not os.path.exists(y_scaler_id):
            e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound.value)
            raise e

        # model_id=f'curve_recon_{model_id}.pt'
        x_scaler_fit = joblib.load(x_scaler_id)
        y_scaler_fit = joblib.load(y_scaler_id)
        x_scaler_fit.feature_names_in_=None
        x_dataset_data = x_scaler_fit.transform(df.iloc[:, 1:])

        if model_type == 'LSTM':
            model_id = f'curve_recon_{model_id}.pt'
            model = TorchLSTMRegressor.load(model_id)
            df_scaled = pd.concat([
                df.iloc[:, [0]].reset_index(drop=True),  # depth
                pd.DataFrame(x_dataset_data, columns=df.columns[1:])
            ], axis=1)
            # x=self.create_x_dataset(df.iloc[:, 1:],self.look_back)
            x = self.create_x_dataset(df_scaled, self.look_back)

            # 筛选出有数据的行作为预测数据，保留index，后期匹配回原始的数据
            # x_nona_data = x[~(x.iloc[:,1].isna().any(axis=1))]
            x_nona_data_flag = pd.DataFrame(x).notna().all(axis=1)

            x_nona_data =  x.iloc[x_nona_data_flag[x_nona_data_flag == True].index, 1]

            x_array=np.stack(x_nona_data)

            x_predict = np.reshape(x_array, (x_array.shape[0], x_array.shape[1], x_array.shape[2]))

            train_predict = model.predict(x_predict)

        elif model_type == 'XGBoost':
            model_id = f'{cfg.model.path}\curve_recon_{model_id}.json'
            model = xgb.XGBRegressor()
            model.load_model(model_id)
            x_nona_data_flag = pd.DataFrame(x_dataset_data).notna().all(axis=1)
            x_nona = x_dataset_data[x_nona_data_flag]
            train_predict = model.predict(x_nona)
            train_predict = train_predict.reshape(-1, 1)
        else:
                raise ValueError(f"Unsupported model_type: {model_type}")

        #反归一化
        train_predict=y_scaler_fit.inverse_transform(train_predict)

        #关联深度

        df_train_predict=pd.DataFrame( [x_nona_data_flag[x_nona_data_flag == True].index, train_predict.reshape(-1)]).T
        df_train_predict.columns=['depth',model_entity.target_logging]
        df_train_predict.index=df_train_predict['depth']

        df_result=df.iloc[:,0].to_frame('depth').merge(df_train_predict.iloc[:,-1], how='left', left_index=True, right_index=True)

        # print(trainPredict)
        #
        return df_result

    def mape(self, scaler, trainPredict, testPredict):
        # 逆变换到原始尺度
        zero_ratio_threshold = 0.1
        trainPredict_inv = scaler.inverse_transform(trainPredict)
        testPredict_inv = scaler.inverse_transform(testPredict)
        y_train_inv = scaler.inverse_transform(self.y_train)
        y_test_inv = scaler.inverse_transform(self.y_test)

        # 训练集RMSE（可选）
        train_RMSE = math.sqrt(mean_squared_error(y_train_inv, trainPredict_inv))

        # 处理测试集MAPE
        zero_mask = (y_test_inv == 0)
        zero_ratio = np.mean(zero_mask)

        if zero_ratio <= zero_ratio_threshold:
            # 忽略零值点计算MAPE
            non_zero_mask = ~zero_mask
            if np.any(non_zero_mask):
                testMAPE = np.mean(
                    np.abs(y_test_inv[non_zero_mask] - testPredict_inv[non_zero_mask])
                    / y_test_inv[non_zero_mask]
                )
            else:
                testMAPE = np.nan  # 全部为零，无法计算
        else:
            # 使用SMAPE
            denominator = (np.abs(y_test_inv) + np.abs(testPredict_inv)) / 2.0
            # 分母为零时（真实值和预测值同时为0）定义该项误差为0
            smape_per_point = np.where(
                denominator == 0,
                0,
                np.abs(y_test_inv - testPredict_inv) / denominator
            )
            testMAPE = np.mean(smape_per_point)

        testmse = mean_squared_error(y_test_inv, testPredict_inv)
        testmae = np.mean(np.abs(y_test_inv - testPredict_inv))

        return testMAPE, trainPredict_inv, testPredict_inv, testmse, testmae
